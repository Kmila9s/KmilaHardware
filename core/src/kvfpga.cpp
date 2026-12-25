// kvfpga: the virtual FPGA core (docs/KVFPGA.md «Modelo de ejecución», «Formato .kbit»: v1 and v2). C++11 or later, no
// dynamic memory. kvfpga_open() checks every index, width and range of the image once; evaluation trusts it after
// that, and never writes outside the arena or reads outside the image and the arena.
#include "kvfpga.h"
#include "kvfpga_blocks.h"
#include "kvfpga_record.h"

#include <stdio.h>
#include <string.h>

#if defined(__BYTE_ORDER__) && defined(__ORDER_LITTLE_ENDIAN__) && __BYTE_ORDER__ != __ORDER_LITTLE_ENDIAN__
#error "kvfpga reads the .kbit in place: it needs a little-endian CPU"
#endif

namespace {

// ---- The format (docs/KVFPGA.md «Formato .kbit») ----

struct Header {
  char magic[4];
  uint16_t version;
  uint16_t flags;
  uint32_t length, crc, words, vectors, instructions, registers, memories, write_ports, memory_words, ports, watches,
      name_bytes, pins, drivers;  // drivers: format 4's section; reserved (0, not read) in formats 1 and 2
};
struct Vector {
  uint32_t word, width;
};
struct Instr {
  uint8_t op, flags;
  uint16_t reserved;
  uint32_t y, a, b, c, p0, p1, p2;
};
struct Register {
  uint32_t trigger, trigger_bit, d, q, flags, arst, arst_bit, arst_value;
};
struct Memory {
  uint32_t width, rows, offset, first_word;
};
struct WritePort {
  uint32_t memory, clock, clock_bit, flags, en, addr, data, reserved;
};
struct Port {
  uint32_t vector, direction, name_off, name_len;
};
struct Watch {
  uint32_t vector, name_off, name_len;
};
struct Pin {
  uint32_t port, bit, gpio, flags;
};
// Format 2: after the header, then its two sections after the pins.
struct Extension {
  uint32_t blocks, params;
};
struct Block {
  uint32_t type_off, type_len, name_off, name_len, first_port, port_count, first_param, param_count;
};
struct Param {
  uint32_t name_off;
  uint16_t name_len, kind;
  uint32_t a, b;  // NUMBER: low and high words; TEXT: offset and length in the names; PIN: GPIO and flags
};
// Format 4: a port with an enable, after the parameters.
struct Driver {
  uint32_t port, data, enable, reserved;
};

static_assert(sizeof(Header) == KVFPGA_HEADER_BYTES, "header layout");
static_assert(sizeof(Vector) == 8 && sizeof(Instr) == 32 && sizeof(Register) == 32 && sizeof(Memory) == 16 &&
                  sizeof(WritePort) == 32 && sizeof(Port) == 16 && sizeof(Watch) == 12 && sizeof(Pin) == 16 &&
                  sizeof(Extension) == KVFPGA_HEADER_V2_BYTES - KVFPGA_HEADER_BYTES && sizeof(Block) == 32 &&
                  sizeof(Param) == 16 && sizeof(Driver) == 16,
              "entry layout");

// A port the host writes: an input, what a block drives into the design, or an inout's outside value.
inline bool host_writes(uint32_t direction) {
  return direction == KVFPGA_DIR_INPUT || direction == KVFPGA_DIR_FROM_BLOCK || direction == KVFPGA_DIR_INOUT;
}
inline bool has_enable(uint32_t direction) { return direction == KVFPGA_DIR_TRISTATE || direction == KVFPGA_DIR_INOUT; }
inline bool block_port(uint32_t direction) { return direction == KVFPGA_DIR_FROM_BLOCK || direction == KVFPGA_DIR_TO_BLOCK; }

// Register flags: bit 0 rising edge (a latch: enabled at 1); bit 1 asynchronous reset; bit 2 reset active at 1;
// bit 3 latch.
const uint32_t kRising = 1, kHasArst = 2, kArstHigh = 4, kLatch = 8;
// Instruction flags.
const uint8_t kSigned = 1, kFillSign = 2;

enum Op : uint8_t {
  OP_COPY = 0x01, OP_EXT = 0x02,
  OP_NOT = 0x10, OP_AND = 0x11, OP_OR = 0x12, OP_XOR = 0x13, OP_XNOR = 0x14,
  OP_ADD = 0x20, OP_SUB = 0x21, OP_NEG = 0x22, OP_MUL = 0x23,
  OP_DIVU = 0x24, OP_DIVS = 0x25, OP_MODU = 0x26, OP_MODS = 0x27, OP_DIVFLOOR = 0x28, OP_MODFLOOR = 0x29,
  OP_EQ = 0x30, OP_NE = 0x31, OP_LTU = 0x32, OP_LTS = 0x33, OP_LEU = 0x34, OP_LES = 0x35,
  OP_REDAND = 0x40, OP_REDOR = 0x41, OP_REDXOR = 0x42,
  OP_SHL = 0x50, OP_SHRU = 0x51, OP_SHRS = 0x52, OP_SHIFT = 0x53, OP_SEL = 0x54,
  OP_MUX = 0x60,
  OP_MEMRD = 0x70
};

// Which operands an operation reads and the widths they must have.
enum Shape { S_NONE, S_COPY, S_EXT, S_UNARY, S_BINARY, S_COMPARE, S_REDUCE, S_SHIFT, S_SEL, S_MUX, S_MEMRD };

Shape shape_of(uint8_t op) {
  switch (op) {
    case OP_COPY: return S_COPY;
    case OP_EXT: return S_EXT;
    case OP_NOT: case OP_NEG: return S_UNARY;
    case OP_AND: case OP_OR: case OP_XOR: case OP_XNOR: case OP_ADD: case OP_SUB: case OP_MUL: case OP_DIVU:
    case OP_DIVS: case OP_MODU: case OP_MODS: case OP_DIVFLOOR: case OP_MODFLOOR: return S_BINARY;
    case OP_EQ: case OP_NE: case OP_LTU: case OP_LTS: case OP_LEU: case OP_LES: return S_COMPARE;
    case OP_REDAND: case OP_REDOR: case OP_REDXOR: return S_REDUCE;
    case OP_SHL: case OP_SHRU: case OP_SHRS: case OP_SHIFT: return S_SHIFT;
    case OP_SEL: return S_SEL;
    case OP_MUX: return S_MUX;
    case OP_MEMRD: return S_MEMRD;
    default: return S_NONE;
  }
}

const char* op_name(uint32_t op) {
  switch (op) {
    case OP_COPY: return "COPY"; case OP_EXT: return "EXT"; case OP_NOT: return "NOT"; case OP_AND: return "AND";
    case OP_OR: return "OR"; case OP_XOR: return "XOR"; case OP_XNOR: return "XNOR"; case OP_ADD: return "ADD";
    case OP_SUB: return "SUB"; case OP_NEG: return "NEG"; case OP_MUL: return "MUL"; case OP_DIVU: return "DIVU";
    case OP_DIVS: return "DIVS"; case OP_MODU: return "MODU"; case OP_MODS: return "MODS";
    case OP_DIVFLOOR: return "DIVFLOOR"; case OP_MODFLOOR: return "MODFLOOR"; case OP_EQ: return "EQ";
    case OP_NE: return "NE"; case OP_LTU: return "LTU"; case OP_LTS: return "LTS"; case OP_LEU: return "LEU";
    case OP_LES: return "LES"; case OP_REDAND: return "REDAND"; case OP_REDOR: return "REDOR";
    case OP_REDXOR: return "REDXOR"; case OP_SHL: return "SHL"; case OP_SHRU: return "SHRU"; case OP_SHRS: return "SHRS";
    case OP_SHIFT: return "SHIFT"; case OP_SEL: return "SEL"; case OP_MUX: return "MUX"; case OP_MEMRD: return "MEMRD";
    default: return "?";
  }
}

// ---- Bits and words ----

inline uint32_t words_of(uint32_t width) { return (uint32_t)(((uint64_t)width + 31) >> 5); }
inline uint32_t top_mask(uint32_t width) {
  uint32_t r = width & 31u;
  return r ? (1u << r) - 1u : 0xFFFFFFFFu;
}
inline uint32_t bit_of(const uint32_t* v, uint32_t i) { return (v[i >> 5] >> (i & 31u)) & 1u; }

// n (1..32) bits from bit `pos`; the field lies inside the vector.
inline uint32_t get_bits(const uint32_t* v, uint32_t pos, uint32_t n) {
  uint32_t w = pos >> 5, off = pos & 31u;
  uint32_t value = v[w] >> off;
  if (off != 0 && off + n > 32) value |= v[w + 1] << (32 - off);
  return n == 32 ? value : value & ((1u << n) - 1u);
}

inline void set_bits(uint32_t* v, uint32_t pos, uint32_t n, uint32_t value) {
  uint32_t w = pos >> 5, off = pos & 31u;
  uint32_t mask = n == 32 ? 0xFFFFFFFFu : (1u << n) - 1u;
  value &= mask;
  v[w] = (v[w] & ~(mask << off)) | (value << off);
  if (off != 0 && off + n > 32) {
    uint32_t rest = (1u << (off + n - 32)) - 1u;
    v[w + 1] = (v[w + 1] & ~rest) | ((value >> (32 - off)) & rest);
  }
}

const int64_t kFar = (int64_t)1 << 40;  // farther than any bit of any vector

// y[i] = a[off + i] where 0 ≤ off + i < wa; 0 below, `fill` above. y does not share words with a.
void extract(uint32_t* y, uint32_t wy, const uint32_t* a, uint32_t wa, int64_t off, uint32_t fill) {
  for (uint32_t i = 0; i < wy; i += 32) {
    uint32_t n = wy - i < 32 ? wy - i : 32;
    int64_t s = off + i;
    // Bits k0..k1-1 of this word come from a; below k0 they are 0, from k1 up they are `fill`.
    int64_t k0 = s < 0 ? -s : 0, k1 = (int64_t)wa - s;
    if (k0 > n) k0 = n;
    if (k1 > n) k1 = n;
    if (k1 < k0) k1 = k0;
    uint32_t value = k1 > k0 ? get_bits(a, (uint32_t)(s + k0), (uint32_t)(k1 - k0)) << k0 : 0u;
    if (fill && k1 < n) value |= (n == 32 ? 0xFFFFFFFFu : (1u << n) - 1u) & ~((1u << k1) - 1u);
    y[i >> 5] = value;
  }
}

// The value of b (wb bits, two's complement when `is_signed`), held within ±kFar.
int64_t amount(const uint32_t* b, uint32_t wb, bool is_signed) {
  uint32_t n = words_of(wb);
  bool negative = is_signed && bit_of(b, wb - 1);
  // Words above the low 64 bits may only repeat the sign; otherwise the value is beyond ±2^63.
  uint32_t ext = negative ? 0xFFFFFFFFu : 0u;
  for (uint32_t i = 2; i < n; i++) {
    uint32_t expect = i == n - 1 ? ext & top_mask(wb) : ext;
    if (b[i] != expect) return negative ? -kFar : kFar;
  }
  uint64_t v = (uint64_t)b[0] | (n > 1 ? (uint64_t)b[1] << 32 : 0);
  if (!negative) return v >= (uint64_t)kFar ? kFar : (int64_t)v;
  if (wb < 64)
    v |= ~(uint64_t)0 << wb;  // sign-extended to 64 bits
  else if (wb > 64 && !(v >> 63))
    return -kFar;  // below -2^63
  int64_t s = (int64_t)v;
  return s < -kFar ? -kFar : s;
}

void add(uint32_t* y, const uint32_t* a, const uint32_t* b, uint32_t n, uint64_t carry, bool invert_b) {
  for (uint32_t i = 0; i < n; i++) {
    uint64_t t = (uint64_t)a[i] + (invert_b ? ~b[i] : b[i]) + carry;
    y[i] = (uint32_t)t;
    carry = t >> 32;
  }
}

void negate(uint32_t* y, const uint32_t* a, uint32_t n) {
  uint64_t carry = 1;
  for (uint32_t i = 0; i < n; i++) {
    uint64_t t = (uint64_t)(uint32_t)~a[i] + carry;
    y[i] = (uint32_t)t;
    carry = t >> 32;
  }
}

int compare_unsigned(const uint32_t* a, const uint32_t* b, uint32_t n) {
  for (uint32_t i = n; i-- > 0;)
    if (a[i] != b[i]) return a[i] < b[i] ? -1 : 1;
  return 0;
}

int compare_signed(const uint32_t* a, const uint32_t* b, uint32_t width) {
  uint32_t sa = bit_of(a, width - 1), sb = bit_of(b, width - 1);
  if (sa != sb) return sa ? -1 : 1;
  return compare_unsigned(a, b, words_of(width));
}

bool is_zero(const uint32_t* a, uint32_t n) {
  for (uint32_t i = 0; i < n; i++)
    if (a[i]) return false;
  return true;
}

// q = a / b, r = a % b (unsigned, n words, b ≠ 0); q and r share no words with a and b.
void divide(uint32_t* q, uint32_t* r, const uint32_t* a, const uint32_t* b, uint32_t width) {
  uint32_t n = words_of(width);
  if (n <= 2) {
    uint64_t av = (uint64_t)a[0] | (n > 1 ? (uint64_t)a[1] << 32 : 0);
    uint64_t bv = (uint64_t)b[0] | (n > 1 ? (uint64_t)b[1] << 32 : 0);
    uint64_t qv = av / bv, rv = av % bv;
    q[0] = (uint32_t)qv;
    r[0] = (uint32_t)rv;
    if (n > 1) {
      q[1] = (uint32_t)(qv >> 32);
      r[1] = (uint32_t)(rv >> 32);
    }
    return;
  }
  memset(q, 0, n * 4u);
  memset(r, 0, n * 4u);
  for (uint32_t i = width; i-- > 0;) {
    uint32_t out = r[n - 1] >> 31;  // the bit shifted out of the n words: r ≥ 2^(32n) > b
    for (uint32_t k = n - 1; k > 0; k--) r[k] = (r[k] << 1) | (r[k - 1] >> 31);
    r[0] = (r[0] << 1) | bit_of(a, i);
    if (out || compare_unsigned(r, b, n) >= 0) {
      add(r, r, b, n, 1, true);
      q[i >> 5] |= 1u << (i & 31u);
    }
  }
}

}  // namespace

// ---- The handle ----

namespace {

// Where each section of a checked image is, and how much arena it needs.
struct Layout {
  const Header* h;
  const Vector* vec;
  const uint32_t* init_state;
  const Instr* code;
  const Register* regs;
  const Memory* mems;
  const WritePort* wps;
  const uint32_t* init_mem;
  const Port* ports;
  const Watch* watches;
  const char* names;
  const Pin* pins;
  const Block* blocks;  // format 2; none in format 1
  const Param* params;
  const Driver* drivers;  // format 4; none before
  uint32_t block_count, param_count, driver_count;
  uint32_t capture_words, scratch_words;
  uint64_t arena_bytes;
};

}  // namespace

struct kvfpga {
  Layout l;           // the image, read in place
  uint32_t* state;    // words + 1 (a zero word after the last vector)
  uint32_t* mem;      // memory_words
  uint32_t* capture;  // what the flip-flops and write ports that fired take, before any of them commits
  uint32_t* scratch;  // 4 buffers of `l.scratch_words`, for division
  uint8_t* last;      // registers + write ports: the clock bit at the last settle
  uint8_t* fired;
  uint8_t* feeds;     // per port: 1 when an instruction reads its words (an input no instruction reads, such as a
                      // clock, changes nothing the instructions compute)
  bool stale;         // an input an instruction reads changed since the instructions last ran
  uint64_t edges;
  uint32_t last_changed_kind, last_changed;
};

namespace {

// ---- Checking an image ----

int32_t fail(kvfpga_error* e, int32_t code, uint32_t kind, uint32_t index, uint32_t field, uint32_t expected,
             uint32_t got, uint32_t op = 0) {
  if (e) {
    e->code = code;
    e->kind = kind;
    e->index = index;
    e->field = field;
    e->op = op;
    e->expected = expected;
    e->got = got;
  }
  return code;
}

inline uint32_t clamp32(uint64_t v) { return v > 0xFFFFFFFFu ? 0xFFFFFFFFu : (uint32_t)v; }
inline uint64_t align(uint64_t v, uint64_t to) { return (v + to - 1) & ~(to - 1); }

struct Checker {
  const Layout& l;
  kvfpga_error* e;
  uint32_t kind, index, op;

  uint32_t width(uint32_t v) const { return l.vec[v].width; }

  // A vector index of field `field`.
  int32_t vector(uint32_t field, uint32_t v) const {
    return v < l.h->vectors ? int32_t(KVFPGA_OK) : fail(e, KVFPGA_E_OPERAND, kind, index, field, l.h->vectors, v, op);
  }
  int32_t vector_width(uint32_t field, uint32_t v, uint32_t expected) const {
    int32_t s = vector(field, v);
    if (s) return s;
    return width(v) == expected ? int32_t(KVFPGA_OK) : fail(e, KVFPGA_E_WIDTH, kind, index, field, expected, width(v), op);
  }
  int32_t bit(uint32_t field, uint32_t v, uint32_t b) const {
    int32_t s = vector(field, v);
    if (s) return s;
    return b < width(v) ? int32_t(KVFPGA_OK) : fail(e, KVFPGA_E_BITFIELD, kind, index, field, width(v), b, op);
  }
  // y must not share words with an operand (the core writes y while it reads them).
  int32_t apart(uint32_t y, uint32_t field, uint32_t v) const {
    uint32_t y0 = l.vec[y].word, y1 = y0 + words_of(width(y));
    uint32_t v0 = l.vec[v].word, v1 = v0 + words_of(width(v));
    return (y1 <= v0 || v1 <= y0) ? int32_t(KVFPGA_OK) : fail(e, KVFPGA_E_OVERLAP, kind, index, field, 0, v, op);
  }
  int32_t name(uint32_t off, uint32_t len) const {
    uint64_t end = (uint64_t)off + len;
    return end <= l.h->name_bytes ? int32_t(KVFPGA_OK)
                                  : fail(e, KVFPGA_E_NAME, kind, index, KVFPGA_FIELD_NONE, l.h->name_bytes, clamp32(end));
  }
};

inline bool uses_b(Shape s) { return s == S_BINARY || s == S_COMPARE || s == S_SHIFT || s == S_SEL || s == S_MUX; }

#define KV_TRY(x)               \
  do {                          \
    int32_t s_ = (x);           \
    if (s_ != KVFPGA_OK) return s_; \
  } while (0)

int32_t check_instruction(const Layout& l, uint32_t i, kvfpga_error* e) {
  const Instr& in = l.code[i];
  Checker c = {l, e, KVFPGA_KIND_INSTRUCTION, i, in.op};
  Shape s = shape_of(in.op);
  if (s == S_NONE) return fail(e, KVFPGA_E_OPCODE, KVFPGA_KIND_INSTRUCTION, i, KVFPGA_FIELD_NONE, 0, in.op, in.op);
  KV_TRY(c.vector(KVFPGA_FIELD_Y, in.y));
  KV_TRY(c.vector(KVFPGA_FIELD_A, in.a));
  KV_TRY(c.apart(in.y, KVFPGA_FIELD_A, in.a));
  uint32_t wy = c.width(in.y), wa = c.width(in.a);
  if (uses_b(s)) {
    KV_TRY(c.vector(KVFPGA_FIELD_B, in.b));
    KV_TRY(c.apart(in.y, KVFPGA_FIELD_B, in.b));
  }
  switch (s) {
    case S_COPY: {
      uint64_t dst_end = (uint64_t)in.p0 + in.p2, src_end = (uint64_t)in.p1 + in.p2;
      if (in.p2 == 0 || dst_end > wy)
        return fail(e, KVFPGA_E_BITFIELD, KVFPGA_KIND_INSTRUCTION, i, KVFPGA_FIELD_Y, wy, clamp32(dst_end), in.op);
      if (src_end > wa)
        return fail(e, KVFPGA_E_BITFIELD, KVFPGA_KIND_INSTRUCTION, i, KVFPGA_FIELD_A, wa, clamp32(src_end), in.op);
      return KVFPGA_OK;
    }
    case S_EXT: case S_REDUCE: case S_SEL: case S_MEMRD: break;
    case S_UNARY: case S_SHIFT: KV_TRY(c.vector_width(KVFPGA_FIELD_A, in.a, wy)); break;
    case S_BINARY:
    case S_MUX:
      KV_TRY(c.vector_width(KVFPGA_FIELD_A, in.a, wy));
      KV_TRY(c.vector_width(KVFPGA_FIELD_B, in.b, wy));
      break;
    case S_COMPARE: KV_TRY(c.vector_width(KVFPGA_FIELD_B, in.b, wa)); break;
    default: break;
  }
  if ((s == S_COMPARE || s == S_REDUCE) && wy != 1)
    return fail(e, KVFPGA_E_WIDTH, KVFPGA_KIND_INSTRUCTION, i, KVFPGA_FIELD_Y, 1, wy, in.op);
  if (s == S_MUX) {
    KV_TRY(c.vector_width(KVFPGA_FIELD_C, in.c, 1));
    KV_TRY(c.apart(in.y, KVFPGA_FIELD_C, in.c));
  }
  if (s == S_MEMRD) {
    if (in.p0 >= l.h->memories)
      return fail(e, KVFPGA_E_OPERAND, KVFPGA_KIND_INSTRUCTION, i, KVFPGA_FIELD_MEMORY, l.h->memories, in.p0, in.op);
    KV_TRY(c.vector_width(KVFPGA_FIELD_Y, in.y, l.mems[in.p0].width));
  }
  return KVFPGA_OK;
}

int32_t check_register(const Layout& l, uint32_t i, kvfpga_error* e) {
  const Register& r = l.regs[i];
  Checker c = {l, e, KVFPGA_KIND_REGISTER, i, 0};
  KV_TRY(c.bit(KVFPGA_FIELD_TRIGGER, r.trigger, r.trigger_bit));
  KV_TRY(c.vector(KVFPGA_FIELD_Q, r.q));
  KV_TRY(c.vector_width(KVFPGA_FIELD_D, r.d, c.width(r.q)));
  if (r.flags & kHasArst) {
    KV_TRY(c.bit(KVFPGA_FIELD_ARST, r.arst, r.arst_bit));
    KV_TRY(c.vector_width(KVFPGA_FIELD_ARST_VALUE, r.arst_value, c.width(r.q)));
  }
  return KVFPGA_OK;
}

int32_t check_write_port(const Layout& l, uint32_t i, kvfpga_error* e) {
  const WritePort& w = l.wps[i];
  Checker c = {l, e, KVFPGA_KIND_WRITE_PORT, i, 0};
  if (w.memory >= l.h->memories)
    return fail(e, KVFPGA_E_OPERAND, KVFPGA_KIND_WRITE_PORT, i, KVFPGA_FIELD_MEMORY, l.h->memories, w.memory);
  uint32_t width = l.mems[w.memory].width;
  KV_TRY(c.bit(KVFPGA_FIELD_CLOCK, w.clock, w.clock_bit));
  KV_TRY(c.vector_width(KVFPGA_FIELD_EN, w.en, width));
  KV_TRY(c.vector_width(KVFPGA_FIELD_DATA, w.data, width));
  return c.vector(KVFPGA_FIELD_ADDR, w.addr);
}

int32_t check_blocks(const Layout& l, kvfpga_error* e);
int32_t check_drivers(const Layout& l, kvfpga_error* e);

int32_t parse(const uint8_t* image, uint32_t length, Layout* l, kvfpga_error* e) {
  if (!image || length < KVFPGA_HEADER_BYTES)
    return fail(e, KVFPGA_E_SHORT, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, KVFPGA_HEADER_BYTES, image ? length : 0);
  if (((uintptr_t)image & 3u) != 0) return fail(e, KVFPGA_E_ALIGN, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_IMAGE, 4, 0);
  const Header* h = (const Header*)image;
  if (memcmp(h->magic, "KBIT", 4) != 0) return fail(e, KVFPGA_E_MAGIC, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, 0, 0);
  if (h->version != KVFPGA_FORMAT_VERSION && h->version != KVFPGA_FORMAT_BLOCKS && h->version != KVFPGA_FORMAT_TRISTATE)
    return fail(e, KVFPGA_E_VERSION, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, KVFPGA_FORMAT_TRISTATE, h->version);
  const bool with_blocks = h->version != KVFPGA_FORMAT_VERSION;  // formats 2 and 4: the extension, blocks, parameters
  const bool with_drivers = h->version == KVFPGA_FORMAT_TRISTATE;
  const uint32_t header_bytes = with_blocks ? KVFPGA_HEADER_V2_BYTES : KVFPGA_HEADER_BYTES;
  if (length < header_bytes) return fail(e, KVFPGA_E_SHORT, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, header_bytes, length);
  if (h->length < header_bytes)
    return fail(e, KVFPGA_E_LAYOUT, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, h->length, header_bytes);
  if (h->length > length) return fail(e, KVFPGA_E_SHORT, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, h->length, length);
  uint32_t crc = kvfpga_crc32(image + 16, h->length - 16);
  if (crc != h->crc) return fail(e, KVFPGA_E_CRC, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, h->crc, crc);

  uint64_t at = header_bytes;
  const uint8_t* base = image;
  auto take = [&](uint64_t bytes) -> const uint8_t* {
    const uint8_t* p = base + (at <= h->length ? at : 0);
    at = align(at + bytes, 4);
    return p;
  };
  l->h = h;
  l->vec = (const Vector*)take((uint64_t)h->vectors * 8);
  l->init_state = (const uint32_t*)take((uint64_t)h->words * 4);
  l->code = (const Instr*)take((uint64_t)h->instructions * 32);
  l->regs = (const Register*)take((uint64_t)h->registers * 32);
  l->mems = (const Memory*)take((uint64_t)h->memories * 16);
  l->wps = (const WritePort*)take((uint64_t)h->write_ports * 32);
  l->init_mem = (const uint32_t*)take((uint64_t)h->memory_words * 4);
  l->ports = (const Port*)take((uint64_t)h->ports * 16);
  l->watches = (const Watch*)take((uint64_t)h->watches * 12);
  l->names = (const char*)take(h->name_bytes);
  l->pins = (const Pin*)take((uint64_t)h->pins * 16);
  const Extension* x = with_blocks ? (const Extension*)(image + KVFPGA_HEADER_BYTES) : nullptr;
  l->block_count = x ? x->blocks : 0;
  l->param_count = x ? x->params : 0;
  l->blocks = (const Block*)take((uint64_t)l->block_count * 32);
  l->params = (const Param*)take((uint64_t)l->param_count * 16);
  l->driver_count = with_drivers ? h->drivers : 0;
  l->drivers = (const Driver*)take((uint64_t)l->driver_count * 16);
  if (at != h->length) return fail(e, KVFPGA_E_LAYOUT, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, h->length, clamp32(at));

  uint32_t widest = 1;
  for (uint32_t i = 0; i < h->vectors; i++) {
    const Vector& v = l->vec[i];
    uint64_t end = (uint64_t)v.word + words_of(v.width);
    if (v.width == 0) return fail(e, KVFPGA_E_VECTOR, KVFPGA_KIND_VECTOR, i, KVFPGA_FIELD_NONE, 1, 0);
    if (end > h->words) return fail(e, KVFPGA_E_VECTOR, KVFPGA_KIND_VECTOR, i, KVFPGA_FIELD_NONE, h->words, clamp32(end));
    if (v.width > widest) widest = v.width;
  }
  for (uint32_t i = 0; i < h->memories; i++) {
    const Memory& m = l->mems[i];
    uint64_t end = (uint64_t)m.first_word + (uint64_t)m.rows * words_of(m.width);
    if (m.width == 0 || m.rows == 0 || end > h->memory_words)
      return fail(e, KVFPGA_E_MEMORY, KVFPGA_KIND_MEMORY, i, KVFPGA_FIELD_NONE, h->memory_words, clamp32(end));
  }
  for (uint32_t i = 0; i < h->instructions; i++) KV_TRY(check_instruction(*l, i, e));
  uint64_t capture = 0;
  for (uint32_t i = 0; i < h->registers; i++) {
    KV_TRY(check_register(*l, i, e));
    if (!(l->regs[i].flags & kLatch)) capture += words_of(l->vec[l->regs[i].q].width);
  }
  for (uint32_t i = 0; i < h->write_ports; i++) {
    KV_TRY(check_write_port(*l, i, e));
    const WritePort& w = l->wps[i];
    capture += (uint64_t)words_of(l->vec[w.en].width) * 2 + words_of(l->vec[w.addr].width);
  }
  for (uint32_t i = 0; i < h->ports; i++) {
    const Port& p = l->ports[i];
    Checker c = {*l, e, KVFPGA_KIND_PORT, i, 0};
    KV_TRY(c.vector(KVFPGA_FIELD_VECTOR, p.vector));
    const uint32_t directions =
        with_drivers ? KVFPGA_DIR_INOUT + 1 : with_blocks ? KVFPGA_DIR_TO_BLOCK + 1 : KVFPGA_DIR_OUTPUT + 1;
    if (p.direction >= directions || p.direction == KVFPGA_DIR_WATCH)
      return fail(e, KVFPGA_E_OPERAND, KVFPGA_KIND_PORT, i, KVFPGA_FIELD_DIRECTION, directions, p.direction);
    KV_TRY(c.name(p.name_off, p.name_len));
  }
  for (uint32_t i = 0; i < h->watches; i++) {
    Checker c = {*l, e, KVFPGA_KIND_WATCH, i, 0};
    KV_TRY(c.vector(KVFPGA_FIELD_VECTOR, l->watches[i].vector));
    KV_TRY(c.name(l->watches[i].name_off, l->watches[i].name_len));
  }
  for (uint32_t i = 0; i < h->pins; i++) {
    const Pin& p = l->pins[i];
    if (p.port >= h->ports) return fail(e, KVFPGA_E_OPERAND, KVFPGA_KIND_PIN, i, KVFPGA_FIELD_PORT, h->ports, p.port);
    if (block_port(l->ports[p.port].direction))  // a block's pins are its parameters, not the design's ports
      return fail(e, KVFPGA_E_BLOCK_PORT, KVFPGA_KIND_PIN, i, KVFPGA_FIELD_PORT, 0, p.port);
    Checker c = {*l, e, KVFPGA_KIND_PIN, i, 0};
    KV_TRY(c.bit(KVFPGA_FIELD_BIT, l->ports[p.port].vector, p.bit));
  }
  KV_TRY(check_blocks(*l, e));
  KV_TRY(check_drivers(*l, e));

  l->capture_words = clamp32(capture);
  l->scratch_words = words_of(widest);
  uint64_t words = (uint64_t)h->words + 1 + h->memory_words + capture + 4 * (uint64_t)l->scratch_words;
  l->arena_bytes =
      align(sizeof(kvfpga), 8) + align(words * 4 + 2 * ((uint64_t)h->registers + h->write_ports) + h->ports, 8);
  return KVFPGA_OK;
}

// Format 2's blocks: each lists consecutive ports of a block's directions, after the previous block's, and together
// they list every such port once; their parameters lie in the parameter section, and their names in the names.
int32_t check_blocks(const Layout& l, kvfpga_error* e) {
  uint32_t next_port = 0, listed = 0, owned = 0;
  for (uint32_t i = 0; i < l.h->ports; i++) owned += block_port(l.ports[i].direction) ? 1u : 0u;
  for (uint32_t i = 0; i < l.block_count; i++) {
    const Block& b = l.blocks[i];
    Checker c = {l, e, KVFPGA_KIND_BLOCK, i, 0};
    KV_TRY(c.name(b.type_off, b.type_len));
    KV_TRY(c.name(b.name_off, b.name_len));
    if (b.first_port < next_port || (uint64_t)b.first_port + b.port_count > l.h->ports)
      return fail(e, KVFPGA_E_OPERAND, KVFPGA_KIND_BLOCK, i, KVFPGA_FIELD_PORT, l.h->ports,
                  clamp32((uint64_t)b.first_port + b.port_count));
    for (uint32_t k = b.first_port; k < b.first_port + b.port_count; k++)
      if (!block_port(l.ports[k].direction)) return fail(e, KVFPGA_E_BLOCK_PORT, KVFPGA_KIND_BLOCK, i, KVFPGA_FIELD_PORT, 0, k);
    next_port = b.first_port + b.port_count;
    listed += b.port_count;
    if ((uint64_t)b.first_param + b.param_count > l.param_count)
      return fail(e, KVFPGA_E_OPERAND, KVFPGA_KIND_BLOCK, i, KVFPGA_FIELD_PARAM, l.param_count,
                  clamp32((uint64_t)b.first_param + b.param_count));
  }
  if (listed != owned)  // the first port of a block's direction that no block lists
    for (uint32_t i = 0; i < l.h->ports; i++) {
      bool mine = false;
      for (uint32_t k = 0; k < l.block_count && !mine; k++)
        mine = i >= l.blocks[k].first_port && i < l.blocks[k].first_port + l.blocks[k].port_count;
      if (block_port(l.ports[i].direction) && !mine)
        return fail(e, KVFPGA_E_BLOCK_PORT, KVFPGA_KIND_PORT, i, KVFPGA_FIELD_DIRECTION, 0, l.ports[i].direction);
    }
  for (uint32_t i = 0; i < l.param_count; i++) {
    const Param& p = l.params[i];
    Checker c = {l, e, KVFPGA_KIND_PARAM, i, 0};
    KV_TRY(c.name(p.name_off, p.name_len));
    if (p.kind > KVFPGA_PARAM_PIN) return fail(e, KVFPGA_E_OPERAND, KVFPGA_KIND_PARAM, i, KVFPGA_FIELD_KIND, 3, p.kind);
    const uint64_t text_end = (uint64_t)p.a + p.b;
    if (p.kind == KVFPGA_PARAM_TEXT && text_end > l.h->name_bytes)
      return fail(e, KVFPGA_E_NAME, KVFPGA_KIND_PARAM, i, KVFPGA_FIELD_TEXT, l.h->name_bytes, clamp32(text_end));
  }
  return KVFPGA_OK;
}

// Format 4's drivers: one for each port with an enable, in port order; its data and enable are vectors of the port's
// width, and a tri-state output's data is the port's own vector.
int32_t check_drivers(const Layout& l, kvfpga_error* e) {
  uint32_t next = 0;  // the first port the next entry may name
  for (uint32_t i = 0; i < l.driver_count; i++) {
    const Driver& d = l.drivers[i];
    if (d.port < next || d.port >= l.h->ports || !has_enable(l.ports[d.port].direction))
      return fail(e, KVFPGA_E_DRIVER, KVFPGA_KIND_DRIVER, i, KVFPGA_FIELD_PORT, next, d.port);
    const Port& p = l.ports[d.port];
    Checker c = {l, e, KVFPGA_KIND_DRIVER, i, 0};
    KV_TRY(c.vector_width(KVFPGA_FIELD_DATA, d.data, c.width(p.vector)));
    KV_TRY(c.vector_width(KVFPGA_FIELD_EN, d.enable, c.width(p.vector)));
    if (p.direction == KVFPGA_DIR_TRISTATE && d.data != p.vector)
      return fail(e, KVFPGA_E_DRIVER, KVFPGA_KIND_DRIVER, i, KVFPGA_FIELD_DATA, p.vector, d.data);
    next = d.port + 1;
  }
  for (uint32_t p = 0, k = 0; p < l.h->ports; p++) {  // every port with an enable has its entry
    if (!has_enable(l.ports[p].direction)) continue;
    if (k >= l.driver_count || l.drivers[k].port != p)
      return fail(e, KVFPGA_E_DRIVER, KVFPGA_KIND_PORT, p, KVFPGA_FIELD_NONE, 0, 0);
    k++;
  }
  return KVFPGA_OK;
}

// Whether an instruction reads a word of vector v (instructions read their operands a, b and c by words).
bool read_by_code(const Layout& l, uint32_t v) {
  uint32_t v0 = l.vec[v].word, v1 = v0 + words_of(l.vec[v].width);
  for (uint32_t i = 0; i < l.h->instructions; i++) {
    const Instr& in = l.code[i];
    Shape s = shape_of(in.op);
    const uint32_t operands[3] = {in.a, uses_b(s) ? in.b : in.a, s == S_MUX ? in.c : in.a};
    for (uint32_t k = 0; k < 3; k++) {
      uint32_t o0 = l.vec[operands[k]].word, o1 = o0 + words_of(l.vec[operands[k]].width);
      if (o0 < v1 && v0 < o1) return true;
    }
  }
  return false;
}

// ---- Evaluation ----

inline uint32_t* at(kvfpga* f, uint32_t v) { return f->state + f->l.vec[v].word; }
inline const uint32_t* at(const kvfpga* f, uint32_t v) { return f->state + f->l.vec[v].word; }
inline uint32_t width(const kvfpga* f, uint32_t v) { return f->l.vec[v].width; }

void run(kvfpga* f, const Instr& in) {
  uint32_t* y = at(f, in.y);
  const uint32_t* a = at(f, in.a);
  // b is only checked for the operations that read it: the others may hold anything there.
  const uint32_t* b = f->state + (in.b < f->l.h->vectors ? f->l.vec[in.b].word : 0);
  uint32_t wy = width(f, in.y), ny = words_of(wy);
  uint32_t wa = width(f, in.a), na = words_of(wa);
  switch (in.op) {
    case OP_COPY:
      for (uint32_t done = 0; done < in.p2; done += 32) {
        uint32_t n = in.p2 - done < 32 ? in.p2 - done : 32;
        set_bits(y, in.p0 + done, n, get_bits(a, in.p1 + done, n));
      }
      return;
    case OP_EXT: {
      bool fill = (in.flags & kSigned) && bit_of(a, wa - 1);
      extract(y, wy, a, wa, 0, fill ? 1u : 0u);
      return;
    }
    case OP_NOT: for (uint32_t i = 0; i < ny; i++) y[i] = ~a[i]; break;
    case OP_AND: for (uint32_t i = 0; i < ny; i++) y[i] = a[i] & b[i]; break;
    case OP_OR: for (uint32_t i = 0; i < ny; i++) y[i] = a[i] | b[i]; break;
    case OP_XOR: for (uint32_t i = 0; i < ny; i++) y[i] = a[i] ^ b[i]; break;
    case OP_XNOR: for (uint32_t i = 0; i < ny; i++) y[i] = ~(a[i] ^ b[i]); break;
    case OP_ADD: add(y, a, b, ny, 0, false); break;
    case OP_SUB: add(y, a, b, ny, 1, true); break;
    case OP_NEG: negate(y, a, ny); break;
    case OP_MUL:
      memset(y, 0, ny * 4u);
      for (uint32_t i = 0; i < ny; i++) {
        uint64_t carry = 0;
        for (uint32_t j = 0; i + j < ny; j++) {
          uint64_t t = (uint64_t)a[i] * b[j] + y[i + j] + carry;
          y[i + j] = (uint32_t)t;
          carry = t >> 32;
        }
      }
      break;
    case OP_DIVU: case OP_MODU: case OP_DIVS: case OP_MODS: case OP_DIVFLOOR: case OP_MODFLOOR: {
      uint32_t n = f->l.scratch_words;
      uint32_t *ma = f->scratch, *mb = ma + n, *q = mb + n, *r = q + n;
      bool is_signed = in.op != OP_DIVU && in.op != OP_MODU;
      bool sa = is_signed && bit_of(a, wy - 1), sb = is_signed && bit_of(b, wy - 1);
      if (sa) negate(ma, a, ny); else memcpy(ma, a, ny * 4u);
      if (sb) negate(mb, b, ny); else memcpy(mb, b, ny * 4u);
      ma[ny - 1] &= top_mask(wy);
      mb[ny - 1] &= top_mask(wy);
      if (is_zero(mb, ny)) {  // x / 0 and x mod 0 are 0 (D-HW24)
        memset(y, 0, ny * 4u);
        return;
      }
      divide(q, r, ma, mb, wy);
      bool rest = !is_zero(r, ny);
      switch (in.op) {
        case OP_DIVU: case OP_MODU: memcpy(y, in.op == OP_DIVU ? q : r, ny * 4u); break;
        case OP_DIVS: case OP_DIVFLOOR:
          if (sa != sb) negate(y, q, ny); else memcpy(y, q, ny * 4u);
          if (in.op == OP_DIVFLOOR && sa != sb && rest) {  // toward -inf: one less
            for (uint32_t i = 0; i < ny && y[i]-- == 0; i++) {
            }
          }
          break;
        default:  // OP_MODS (sign of a), OP_MODFLOOR (sign of b)
          if (sa) negate(y, r, ny); else memcpy(y, r, ny * 4u);
          if (in.op == OP_MODFLOOR && sa != sb && rest) add(y, y, b, ny, 0, false);
          break;
      }
      break;
    }
    case OP_EQ: case OP_NE: case OP_LTU: case OP_LTS: case OP_LEU: case OP_LES: {
      int c = (in.op == OP_LTS || in.op == OP_LES) ? compare_signed(a, b, wa) : compare_unsigned(a, b, na);
      bool v = in.op == OP_EQ ? c == 0 : in.op == OP_NE ? c != 0 : (in.op == OP_LTU || in.op == OP_LTS) ? c < 0 : c <= 0;
      y[0] = v ? 1u : 0u;
      return;
    }
    case OP_REDAND: {
      bool v = true;
      for (uint32_t i = 0; i < na; i++) v = v && a[i] == (i == na - 1 ? top_mask(wa) : 0xFFFFFFFFu);
      y[0] = v ? 1u : 0u;
      return;
    }
    case OP_REDOR: y[0] = is_zero(a, na) ? 0u : 1u; return;
    case OP_REDXOR: {
      uint32_t x = 0;
      for (uint32_t i = 0; i < na; i++) x ^= a[i];
      x ^= x >> 16;
      x ^= x >> 8;
      x ^= x >> 4;
      x ^= x >> 2;
      x ^= x >> 1;
      y[0] = x & 1u;
      return;
    }
    case OP_SHL: case OP_SHRU: case OP_SHRS: case OP_SHIFT: {
      int64_t k = amount(b, width(f, in.b), in.op == OP_SHIFT && (in.flags & kSigned));
      bool left = in.op == OP_SHL || k < 0;
      if (in.op == OP_SHL) k = -k;  // SHL: always by |b| to the left; SHIFT: negative goes left
      bool sign_fill = in.op == OP_SHRS || (in.op == OP_SHIFT && (in.flags & kFillSign));
      uint32_t fill = !left && sign_fill ? bit_of(a, wa - 1) : 0u;
      extract(y, wy, a, wa, k, fill);
      return;
    }
    case OP_SEL: {
      int64_t v = amount(b, width(f, in.b), (in.flags & kSigned) != 0), off;
      int64_t stride = in.p0, room = stride ? kFar / stride : kFar;
      off = v > room ? kFar : v < -room ? -kFar : v * stride;
      extract(y, wy, a, wa, off, 0);
      return;
    }
    case OP_MUX: {
      const uint32_t* src = (at(f, in.c)[0] & 1u) ? b : a;
      memcpy(y, src, ny * 4u);
      return;
    }
    case OP_MEMRD: {
      const Memory& m = f->l.mems[in.p0];
      bool far = false;
      for (uint32_t i = 1; i < na; i++) far = far || a[i] != 0;
      uint32_t row = a[0] - m.offset;
      if (far || row >= m.rows) memset(y, 0, ny * 4u);
      else memcpy(y, f->mem + m.first_word + row * ny, ny * 4u);
      return;
    }
    default: return;  // never: open() refused unknown operations
  }
  y[ny - 1] &= top_mask(wy);
}

bool assign(uint32_t* q, const uint32_t* v, uint32_t n) {
  if (memcmp(q, v, n * 4u) == 0) return false;
  memcpy(q, v, n * 4u);
  return true;
}

inline bool arst_active(const kvfpga* f, const Register& r) {
  return (r.flags & kHasArst) && bit_of(at(f, r.arst), r.arst_bit) == ((r.flags & kArstHigh) ? 1u : 0u);
}

// Asynchronous resets and latches; true when some Q changed.
bool levels(kvfpga* f) {
  bool changed = false;
  for (uint32_t i = 0; i < f->l.h->registers; i++) {
    const Register& r = f->l.regs[i];
    const uint32_t* src = nullptr;
    if (arst_active(f, r))
      src = at(f, r.arst_value);
    else if ((r.flags & kLatch) && bit_of(at(f, r.trigger), r.trigger_bit) == ((r.flags & kRising) ? 1u : 0u))
      src = at(f, r.d);
    if (src && assign(at(f, r.q), src, words_of(width(f, r.q)))) {
      changed = true;
      f->last_changed_kind = KVFPGA_KIND_REGISTER;
      f->last_changed = i;
    }
  }
  return changed;
}

// Compares each clock with the last settle's; marks what fired when `take`. True when something fired.
bool edges(kvfpga* f, bool take) {
  bool any = false;
  uint32_t nr = f->l.h->registers;
  for (uint32_t i = 0; i < nr + f->l.h->write_ports; i++) {
    uint32_t clock, bit, flags;
    if (i < nr) {
      const Register& r = f->l.regs[i];
      if (r.flags & kLatch) {
        f->fired[i] = 0;
        continue;
      }
      clock = r.trigger, bit = r.trigger_bit, flags = r.flags;
    } else {
      const WritePort& w = f->l.wps[i - nr];
      clock = w.clock, bit = w.clock_bit, flags = w.flags;
    }
    uint8_t now = (uint8_t)bit_of(at(f, clock), bit), before = f->last[i];
    f->last[i] = now;
    bool edge = (flags & kRising) ? (!before && now) : (before && !now);
    if (edge && i < nr && arst_active(f, f->l.regs[i])) edge = false;  // the reset wins over the clock
    f->fired[i] = take && edge ? 1 : 0;
    any = any || f->fired[i];
  }
  return any;
}

// Every flip-flop and write port that fired takes its inputs as they are now, then all commit together (an FPGA's
// registers sample on the same edge: a shift register moves one place).
void commit(kvfpga* f) {
  uint32_t nr = f->l.h->registers, nw = f->l.h->write_ports;
  uint32_t* cap = f->capture;
  for (uint32_t i = 0; i < nr; i++) {
    if (!f->fired[i]) continue;
    uint32_t n = words_of(width(f, f->l.regs[i].q));
    memcpy(cap, at(f, f->l.regs[i].d), n * 4u);
    cap += n;
  }
  for (uint32_t j = 0; j < nw; j++) {
    if (!f->fired[nr + j]) continue;
    const WritePort& w = f->l.wps[j];
    uint32_t n = words_of(width(f, w.data)), na = words_of(width(f, w.addr));
    memcpy(cap, at(f, w.en), n * 4u);
    memcpy(cap + n, at(f, w.data), n * 4u);
    memcpy(cap + 2 * n, at(f, w.addr), na * 4u);
    cap += 2 * n + na;
  }
  cap = f->capture;
  for (uint32_t i = 0; i < nr; i++) {
    if (!f->fired[i]) continue;
    uint32_t n = words_of(width(f, f->l.regs[i].q));
    memcpy(at(f, f->l.regs[i].q), cap, n * 4u);
    cap += n;
    f->edges++;
    f->last_changed_kind = KVFPGA_KIND_REGISTER;
    f->last_changed = i;
  }
  for (uint32_t j = 0; j < nw; j++) {
    if (!f->fired[nr + j]) continue;
    const WritePort& w = f->l.wps[j];
    const Memory& m = f->l.mems[w.memory];
    uint32_t n = words_of(width(f, w.data)), na = words_of(width(f, w.addr));
    const uint32_t *en = cap, *data = cap + n, *addr = cap + 2 * n;
    cap += 2 * n + na;
    f->edges++;
    f->last_changed_kind = KVFPGA_KIND_WRITE_PORT;
    f->last_changed = j;
    bool far = false;
    for (uint32_t i = 1; i < na; i++) far = far || addr[i] != 0;
    uint32_t row = addr[0] - m.offset;
    if (far || row >= m.rows) continue;  // a write out of range changes nothing (D-HW24)
    uint32_t* cell = f->mem + m.first_word + row * n;
    for (uint32_t k = 0; k < n; k++) cell[k] = (cell[k] & ~en[k]) | (data[k] & en[k]);
  }
}

// The first pass runs the instructions only when an input they read changed (`stale`); every later pass follows a
// latch or a flip-flop that changed, so it runs them.
int32_t settle(kvfpga* f, bool take, kvfpga_error* e) {
  for (uint32_t pass = 0; pass < KVFPGA_MAX_PASSES; pass++) {
    if (pass > 0 || f->stale)
      for (uint32_t i = 0; i < f->l.h->instructions; i++) run(f, f->l.code[i]);
    f->stale = false;
    if (levels(f)) continue;
    if (!edges(f, take)) return KVFPGA_OK;
    commit(f);
  }
  return fail(e, KVFPGA_E_OSCILLATION, f->last_changed_kind, f->last_changed, KVFPGA_FIELD_NONE, KVFPGA_MAX_PASSES, 0);
}

int32_t fill_info(const kvfpga* f, uint32_t vector, uint32_t direction, uint32_t name_off, uint32_t name_len,
               kvfpga_signal_info* info) {
  if (info) {
    info->vector = vector;
    info->direction = direction;
    info->width = f->l.vec[vector].width;
    info->name = f->l.names + name_off;
    info->name_len = name_len;
  }
  return KVFPGA_OK;
}

}  // namespace

// ---- API ----

extern "C" {

uint32_t kvfpga_crc32(const uint8_t* data, uint32_t length) { return kvfpga_crc32_update(0, data, length); }

uint32_t kvfpga_crc32_update(uint32_t crc, const uint8_t* data, uint32_t length) {
  static const uint32_t nibble[16] = {0x00000000u, 0x1DB71064u, 0x3B6E20C8u, 0x26D930ACu, 0x76DC4190u, 0x6B6B51F4u,
                                      0x4DB26158u, 0x5005713Cu, 0xEDB88320u, 0xF00F9344u, 0xD6D6A3E8u, 0xCB61B38Cu,
                                      0x9B64C2B0u, 0x86D3D2D4u, 0xA00AE278u, 0xBDBDF21Cu};
  uint32_t c = ~crc;
  for (uint32_t i = 0; i < length; i++) {
    c ^= data[i];
    c = (c >> 4) ^ nibble[c & 15u];
    c = (c >> 4) ^ nibble[c & 15u];
  }
  return ~c;
}

int32_t kvfpga_measure(const uint8_t* image, uint32_t length, uint32_t* arena_bytes, kvfpga_error* error) {
  Layout l;
  KV_TRY(parse(image, length, &l, error));
  if (l.arena_bytes > 0xFFFFFFFFu)
    return fail(error, KVFPGA_E_ARENA, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, 0xFFFFFFFFu, 0xFFFFFFFFu);
  if (arena_bytes) *arena_bytes = (uint32_t)l.arena_bytes;
  return KVFPGA_OK;
}

kvfpga* kvfpga_open(const uint8_t* image, uint32_t length, void* arena, uint32_t arena_bytes, kvfpga_error* error) {
  Layout l;
  if (parse(image, length, &l, error) != KVFPGA_OK) return nullptr;
  if (!arena || ((uintptr_t)arena & 7u) != 0) {
    fail(error, KVFPGA_E_ALIGN, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, 8, 0);
    return nullptr;
  }
  if (l.arena_bytes > arena_bytes) {
    fail(error, KVFPGA_E_ARENA, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, clamp32(l.arena_bytes), arena_bytes);
    return nullptr;
  }
  kvfpga* f = (kvfpga*)arena;
  memset(f, 0, sizeof(kvfpga));
  f->l = l;
  f->state = (uint32_t*)((uint8_t*)arena + align(sizeof(kvfpga), 8));
  f->mem = f->state + l.h->words + 1;
  f->capture = f->mem + l.h->memory_words;
  f->scratch = f->capture + l.capture_words;
  f->last = (uint8_t*)(f->scratch + 4 * l.scratch_words);
  f->fired = f->last + l.h->registers + l.h->write_ports;
  f->feeds = f->fired + l.h->registers + l.h->write_ports;
  for (uint32_t i = 0; i < l.h->ports; i++) f->feeds[i] = host_writes(l.ports[i].direction) && read_by_code(l, l.ports[i].vector);
  return kvfpga_reset(f, error) == KVFPGA_OK ? f : nullptr;
}

int32_t kvfpga_reset(kvfpga* f, kvfpga_error* error) {
  const Header* h = f->l.h;
  memcpy(f->state, f->l.init_state, (size_t)h->words * 4u);
  f->state[h->words] = 0;
  memcpy(f->mem, f->l.init_mem, (size_t)h->memory_words * 4u);
  memset(f->last, 0, (size_t)(h->registers + h->write_ports) * 2u);  // last and fired
  f->edges = 0;
  f->last_changed_kind = KVFPGA_KIND_NONE;
  f->last_changed = 0;
  f->stale = true;
  KV_TRY(settle(f, false, error));
  return KVFPGA_OK;
}

uint32_t kvfpga_port_count(const kvfpga* f) { return f->l.h->ports; }
uint32_t kvfpga_watch_count(const kvfpga* f) { return f->l.h->watches; }

int32_t kvfpga_port(const kvfpga* f, uint32_t index, kvfpga_signal_info* info) {
  if (index >= f->l.h->ports) return KVFPGA_E_PORT;
  const Port& p = f->l.ports[index];
  return fill_info(f, p.vector, p.direction, p.name_off, p.name_len, info);
}

int32_t kvfpga_watch(const kvfpga* f, uint32_t index, kvfpga_signal_info* info) {
  if (index >= f->l.h->watches) return KVFPGA_E_OPERAND;
  const Watch& w = f->l.watches[index];
  return fill_info(f, w.vector, 2, w.name_off, w.name_len, info);
}

uint32_t kvfpga_pin_count(const kvfpga* f) { return f->l.h->pins; }

uint32_t kvfpga_block_count(const kvfpga* f) { return f->l.block_count; }

int32_t kvfpga_block(const kvfpga* f, uint32_t index, kvfpga_block_info* info) {
  if (index >= f->l.block_count) return KVFPGA_E_OPERAND;
  const Block& b = f->l.blocks[index];
  if (info) {
    info->first_port = b.first_port;
    info->port_count = b.port_count;
    info->first_param = b.first_param;
    info->param_count = b.param_count;
    info->type = f->l.names + b.type_off;
    info->type_len = b.type_len;
    info->name = f->l.names + b.name_off;
    info->name_len = b.name_len;
  }
  return KVFPGA_OK;
}

uint32_t kvfpga_param_count(const kvfpga* f) { return f->l.param_count; }

int32_t kvfpga_param(const kvfpga* f, uint32_t index, kvfpga_param_info* info) {
  if (index >= f->l.param_count) return KVFPGA_E_OPERAND;
  const Param& p = f->l.params[index];
  if (info) {
    memset(info, 0, sizeof *info);
    info->kind = p.kind;
    info->name = f->l.names + p.name_off;
    info->name_len = p.name_len;
    if (p.kind == KVFPGA_PARAM_TEXT) {
      info->text = f->l.names + p.a;
      info->text_len = p.b;
    } else if (p.kind == KVFPGA_PARAM_PIN) {
      info->value = p.a;
      info->flags = p.b;
    } else {
      info->value = (int64_t)((uint64_t)p.b << 32 | p.a);
    }
  }
  return KVFPGA_OK;
}

int32_t kvfpga_pin(const kvfpga* f, uint32_t index, kvfpga_pin_info* info) {
  if (index >= f->l.h->pins) return KVFPGA_E_OPERAND;
  const Pin& p = f->l.pins[index];
  if (info) {
    info->port = p.port;
    info->bit = p.bit;
    info->gpio = p.gpio;
    info->flags = p.flags;
  }
  return KVFPGA_OK;
}

int32_t kvfpga_driver(const kvfpga* f, uint32_t port, kvfpga_driver_info* info) {
  if (port >= f->l.h->ports) return KVFPGA_E_PORT;
  for (uint32_t i = 0; i < f->l.driver_count; i++)  // in port order, checked at open
    if (f->l.drivers[i].port == port) {
      if (info) {
        info->data = f->l.drivers[i].data;
        info->enable = f->l.drivers[i].enable;
      }
      return KVFPGA_OK;
    }
  return KVFPGA_E_DIRECTION;
}

int32_t kvfpga_set_input(kvfpga* f, uint32_t port, const uint32_t* words, uint32_t word_count, kvfpga_error* error) {
  if (port >= f->l.h->ports)
    return fail(error, KVFPGA_E_PORT, KVFPGA_KIND_PORT, port, KVFPGA_FIELD_NONE, f->l.h->ports, port);
  const Port& p = f->l.ports[port];
  if (!host_writes(p.direction))
    return fail(error, KVFPGA_E_DIRECTION, KVFPGA_KIND_PORT, port, KVFPGA_FIELD_NONE, 0, p.direction);
  uint32_t w = width(f, p.vector), n = words_of(w);
  uint32_t* v = at(f, p.vector);
  bool changed = false;
  for (uint32_t i = 0; i < n; i++) {
    uint32_t x = words && i < word_count ? words[i] : 0u;
    if (i == n - 1) x &= top_mask(w);
    changed = changed || x != v[i];
    v[i] = x;
  }
  f->stale = f->stale || (changed && f->feeds[port]);
  return KVFPGA_OK;
}

int32_t kvfpga_settle(kvfpga* f, kvfpga_error* error) { return settle(f, true, error); }

int32_t kvfpga_power_up(kvfpga* f, kvfpga_error* error) { return settle(f, false, error); }

uint32_t kvfpga_read(const kvfpga* f, uint32_t vector, uint32_t* words, uint32_t word_count) {
  if (vector >= f->l.h->vectors) return 0;
  uint32_t w = width(f, vector), n = words_of(w);
  if (words) memcpy(words, at(f, vector), (size_t)(n < word_count ? n : word_count) * 4u);
  return w;
}

uint64_t kvfpga_edges(const kvfpga* f) { return f->edges; }

uint32_t kvfpga_describe(const kvfpga_error* e, char* text, uint32_t size) {
  static const char* const kinds[] = {"",        "vector",     "instruction", "register", "memory",
                                      "write port", "port",    "watch",       "pin",      "block",
                                      "block parameter", "driver"};
  static const char* const fields[] = {"",      "y",        "a",     "b",           "c",     "d",    "q",
                                       "clock/enable", "asynchronous reset", "reset value", "memory", "clock",
                                       "enable", "address", "data",  "vector",      "port",  "bit",  "image",
                                       "arena", "direction", "parameters", "kind", "text"};
  char where[96] = "";
  const char* kind = e->kind < sizeof kinds / sizeof *kinds ? kinds[e->kind] : "element";
  const char* field = e->field < sizeof fields / sizeof *fields ? fields[e->field] : "?";
  if (e->kind == KVFPGA_KIND_INSTRUCTION)
    snprintf(where, sizeof where, "instruction %lu (%s)", (unsigned long)e->index, op_name(e->op));
  else if (e->kind != KVFPGA_KIND_NONE)
    snprintf(where, sizeof where, "%s %lu", kind, (unsigned long)e->index);
  unsigned long x = e->expected, g = e->got;
  int n;
  switch (e->code) {
    case KVFPGA_OK: n = snprintf(text, size, "no error"); break;
    case KVFPGA_E_SHORT:
      n = snprintf(text, size, "the bitstream has %lu bytes; it needs %lu (cut short in transit or on disk: send it again)", g, x);
      break;
    case KVFPGA_E_MAGIC: n = snprintf(text, size, "not a Kmila bitstream (.kbit): it does not start with KBIT"); break;
    case KVFPGA_E_VERSION: {
      // What a newer format brings that an older core (a board's firmware) lacks; and what this core runs.
      const char* uses = g == KVFPGA_FORMAT_BLOCKS ? "the board's blocks (docs/BLOQUES.md)"
                         : g == KVFPGA_FORMAT_TRISTATE ? "a tri-state output or an inout port (docs/KVFPGA.md «Z e inout»)"
                                                       : nullptr;
      const char* runs = x == KVFPGA_FORMAT_TRISTATE ? "formats 1, 2 and 4" : x == KVFPGA_FORMAT_BLOCKS ? "format 2 and older" : "format 1";
      n = uses && x < g
              ? snprintf(text, size, "the bitstream is format %lu: its design uses %s, which this firmware does not run; flash this Kmila's firmware (firmware/: pio run -e esp32dev_debug -t upload)", g, uses)
              : snprintf(text, size, "the bitstream is format %lu; this core runs %s: rebuild it with this Kmila (kmila-board fpga build)", g, runs);
      break;
    }
    case KVFPGA_E_CRC:
      n = snprintf(text, size, "the bitstream is damaged: its CRC32 is 0x%08lx, the header says 0x%08lx; rebuild it or send it again", g, x);
      break;
    case KVFPGA_E_LAYOUT:
      n = snprintf(text, size, "the bitstream's sections end at byte %lu, but the header says it has %lu bytes", g, x);
      break;
    case KVFPGA_E_VECTOR:
      n = g == 0 && x == 1 ? snprintf(text, size, "%s has width 0", where)
                           : snprintf(text, size, "%s ends at word %lu; the state has %lu words", where, g, x);
      break;
    case KVFPGA_E_OPERAND:
      n = e->kind == KVFPGA_KIND_BLOCK  // a block's range of ports or parameters: `got` is where it ends
              ? snprintf(text, size, "%s: its %s end at number %lu, but there are %lu", where,
                         e->field == KVFPGA_FIELD_PARAM ? "parameters" : "ports", g, x)
              : snprintf(text, size, "%s: its %s is number %lu, but there are %lu", where, field, g, x);
      break;
    case KVFPGA_E_WIDTH:
      n = snprintf(text, size, "%s: its %s has width %lu; it must be %lu", where, field, g, x);
      break;
    case KVFPGA_E_OPCODE: n = snprintf(text, size, "%s: unknown operation 0x%02lx", where, (unsigned long)e->op); break;
    case KVFPGA_E_BITFIELD:
      n = snprintf(text, size, "%s: bit %lu of its %s is past its width, %lu", where, g, field, x);
      break;
    case KVFPGA_E_OVERLAP:
      n = snprintf(text, size, "%s writes y over the words of its operand %s (vector %lu); a compiler never does that", where, field, g);
      break;
    case KVFPGA_E_MEMORY:
      n = snprintf(text, size, "%s has no rows or no width, or ends at word %lu; the memory area has %lu words", where, g, x);
      break;
    case KVFPGA_E_NAME:
      n = snprintf(text, size, "%s: its %s ends at byte %lu; the names section has %lu bytes", where,
                   e->field == KVFPGA_FIELD_TEXT ? "text" : "name", g, x);
      break;
    case KVFPGA_E_ALIGN:
      n = snprintf(text, size, "the %s is not at a %lu-byte aligned address", field, x);
      break;
    case KVFPGA_E_ARENA:
      n = snprintf(text, size, "this design needs %lu bytes of memory; there are %lu", x, g);
      break;
    case KVFPGA_E_PORT: n = snprintf(text, size, "port %lu does not exist: the design has %lu ports", g, x); break;
    case KVFPGA_E_DIRECTION:
      n = g == KVFPGA_DIR_TO_BLOCK
              ? snprintf(text, size, "port %lu is what the design drives into a block: only inputs and a block's outputs take values", (unsigned long)e->index)
          : g == KVFPGA_DIR_TRISTATE
              ? snprintf(text, size, "port %lu is a tri-state output: only inputs, a block's outputs and an inout's outside value take values", (unsigned long)e->index)
              : snprintf(text, size, "port %lu is an output: only inputs take values", (unsigned long)e->index);
      break;
    case KVFPGA_E_DRIVER:
      n = e->kind == KVFPGA_KIND_PORT
              ? snprintf(text, size, "%s has an enable (a tri-state output or an inout), and the drivers section has no entry for it: rebuild the .kbit with this Kmila (kmila-board fpga build)", where)
          : e->field == KVFPGA_FIELD_DATA
              ? snprintf(text, size, "%s: a tri-state output's data is its port's vector (%lu); it gives vector %lu: rebuild the .kbit with this Kmila (kmila-board fpga build)", where, x, g)
              : snprintf(text, size, "%s names port %lu, which has no enable, does not exist or comes before the first one it may name (%lu): rebuild the .kbit with this Kmila (kmila-board fpga build)", where, g, x);
      break;
    case KVFPGA_E_BLOCK_PORT:
      n = e->kind == KVFPGA_KIND_PIN
              ? snprintf(text, size, "%s is on port %lu, a block's port: a block's pins are its parameters", where, g)
          : e->kind == KVFPGA_KIND_PORT
              ? snprintf(text, size, "%s has a block's direction (%lu), but no block lists it", where, g)
              : snprintf(text, size, "%s lists port %lu, which is not one of a block's ports", where, g);
      break;
    case KVFPGA_E_BLOCK_TYPE: {
      char types[160] = "";
      size_t at = 0;
      for (uint32_t i = 0; const kvfpga_block_type_info* t = kvfpga_block_type(i); i++)
        if (at < sizeof types) at += (size_t)snprintf(types + at, sizeof types - at, "%s%s", i ? ", " : "", t->name);
      n = snprintf(text, size, "%s is of a type this core does not run (it runs %s): update the firmware, or the Kmila that runs it",
                   where, types);
      break;
    }
    case KVFPGA_E_BLOCK_SHAPE: {
      const kvfpga_block_type_info* t = kvfpga_block_type(e->op);
      const char* type = t ? t->name : "?";
      const char* port = t && e->got < t->port_count ? t->ports[e->got].name : "?";
      const char* rebuild = "rebuild the .kbit with this Kmila (kmila-board fpga build)";
      n = e->field == KVFPGA_FIELD_NONE
              ? snprintf(text, size, "%s has %lu ports; its type %s has %lu: %s", where, g, type, x, rebuild)
          : e->field == KVFPGA_FIELD_VECTOR
              ? snprintf(text, size, "%s: its port %s has %lu bits; type %s gives it %lu: %s", where, port, g, type, x, rebuild)
              : snprintf(text, size, "%s: its port %lu is not %s's %s (its %s differs): %s", where, g, type, port,
                         e->field == KVFPGA_FIELD_DIRECTION ? "direction" : "name", rebuild);
      break;
    }
    case KVFPGA_E_RECORD:
      n = e->op == 0 ? snprintf(text, size, "not a Kmila recording (.krec): its stream does not start with KREC")
          : e->kind == KVFPGA_KIND_PORT
              ? snprintf(text, size, "the recording sets port %lu at byte %lu, which is not an input of this design (or is narrower): replay it with the .kbit it was made with",
                         (unsigned long)e->index, g)
              : snprintf(text, size, "the recording is damaged at byte %lu of %lu (record type %lu): record it again", g, x,
                         (unsigned long)e->op);
      break;
    case KVFPGA_E_RECORD_VERSION:
      n = snprintf(text, size, "the recording is version %lu; this Kmila replays version %lu: replay it with the Kmila that made it, or record it again", g, x);
      break;
    case KVFPGA_E_RECORD_KBIT:
      n = snprintf(text, size, "the recording was made with the .kbit of CRC32 0x%08lx; the one given is 0x%08lx: replay it with that .kbit", x, g);
      break;
    case KVFPGA_E_RECORD_READ:
      n = snprintf(text, size, "the recording was read from byte %lu, and the recorder holds bytes %lu to %lu (those before were "
                   "read and released, those after are not written yet): read from where the last chunk received ended", g, x,
                   (unsigned long)e->index);
      break;
    case KVFPGA_E_DIVERGED: {
      const char* tail = "the design ran differently here than where it was recorded: keep the .kbit and the .krec, they show a Kmila bug";
      switch (e->op) {
        case KVFPGA_DIVERGED_OUTPUTS:
          n = snprintf(text, size, "the outputs differ from the recording's since its last check (CRC32 0x%08lx, recorded 0x%08lx): %s", g, x, tail);
          break;
        case KVFPGA_DIVERGED_SEND:
          n = snprintf(text, size, "%s sent a packet (CRC32 0x%08lx) where the recording has none: %s", where, g, tail);
          break;
        case KVFPGA_DIVERGED_PACKET:
          n = snprintf(text, size, "%s sent a packet with CRC32 0x%08lx; the recording's is 0x%08lx: %s", where, g, x, tail);
          break;
        case KVFPGA_DIVERGED_RETRY:
          n = snprintf(text, size, "%s %s: %s", where,
                       g ? "offered a new packet where the recording offers again the one refused"
                         : "offered again a refused packet where the recording offers a new one",
                       tail);
          break;
        case KVFPGA_DIVERGED_UNASKED:
          n = snprintf(text, size, "the recording answers %s (record type %lu) where the design did not ask: %s", where, x, tail);
          break;
        case KVFPGA_DIVERGED_RECEIVE:
          n = snprintf(text, size, "the recording gives %s a packet of %lu bytes; it takes at most %lu: %s", where, g, x, tail);
          break;
        default: n = snprintf(text, size, "the replay differs from the recording (%lu): %s", (unsigned long)e->op, tail); break;
      }
      break;
    }
    case KVFPGA_E_OSCILLATION:
      n = snprintf(text, size,
                   "the design did not settle in %lu passes (%s changed last): a combinational loop through a latch, "
                   "or a flip-flop whose clock depends on its own output",
                   x, where[0] ? where : "nothing named");
      break;
    default: n = snprintf(text, size, "unknown kvfpga error %ld", (long)e->code); break;
  }
  return n < 0 ? 0u : (uint32_t)n;
}

}  // extern "C"
