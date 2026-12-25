// The virtual FPGA core (core/, docs/KVFPGA.md): the .kbit checks, every instruction (also across words) and the
// settle model (flip-flops sampling together, edges, asynchronous reset, latches, ripple clocks, memories,
// oscillation). The yosys cells over the compiler are tested on the host against yosys eval (conformance/kvfpga).
// Run: pio test -e native -f test_kvfpga
#include <stdio.h>
#include <string.h>
#include <unity.h>

#include <algorithm>
#include <string>
#include <vector>

#include "kvfpga.h"
#include "kvfpga_blocks.h"
#include "kvfpga_record.h"

namespace {

char message[400];

// ---- A .kbit written by hand (docs/KVFPGA.md «Formato .kbit v1») ----

struct Kbit {
  std::vector<uint32_t> vectors, init, code, regs, mems, wps, meminit, ports, watches, blocks, params, drivers;
  std::string names;
  uint32_t vector_count = 0, port_count = 0;
  uint32_t version = KVFPGA_FORMAT_VERSION;  // KVFPGA_FORMAT_BLOCKS writes the extension and the blocks' sections;
                                             // KVFPGA_FORMAT_TRISTATE, those and the drivers

  uint32_t name(const char* text) {
    uint32_t at = (uint32_t)names.size();
    names += text;
    return at;
  }
  // Format 2: a block over `count` ports from `first`, and its parameters (added with param()).
  void block(const char* type, const char* instance, uint32_t first, uint32_t count) {
    uint32_t t = name(type), n = name(instance);
    blocks.insert(blocks.end(), {t, (uint32_t)strlen(type), n, (uint32_t)strlen(instance), first, count,
                                 (uint32_t)params.size() / 4, 0});
  }
  void param(const char* key, uint32_t kind, uint32_t a, uint32_t b) {
    uint32_t k = name(key);
    params.insert(params.end(), {k, (uint32_t)strlen(key) | kind << 16, a, b});
    blocks[blocks.size() - 1]++;  // the last block's param_count
  }

  // A vector of `width` bits whose first words start as `value`.
  uint32_t vec(uint32_t width, std::vector<uint32_t> value = {}) {
    uint32_t word = (uint32_t)init.size(), n = (width + 31) / 32;
    for (uint32_t i = 0; i < n; i++) init.push_back(i < value.size() ? value[i] : 0);
    vectors.push_back(word);
    vectors.push_back(width);
    return vector_count++;
  }
  uint32_t port(uint32_t vector, uint32_t direction, const char* name) {
    ports.insert(ports.end(), {vector, direction, (uint32_t)names.size(), (uint32_t)strlen(name)});
    names += name;
    return port_count++;
  }
  uint32_t input(uint32_t width, const char* name) { return port(vec(width), 0, name); }
  void op(uint8_t code_, uint32_t y, uint32_t a, uint32_t b = 0, uint32_t c = 0, uint8_t flags = 0, uint32_t p0 = 0,
          uint32_t p1 = 0, uint32_t p2 = 0) {
    code.insert(code.end(), {(uint32_t)code_ | ((uint32_t)flags << 8), y, a, b, c, p0, p1, p2});
  }
  void reg(uint32_t trigger, uint32_t trigger_bit, uint32_t d, uint32_t q, uint32_t flags, uint32_t arst = 0,
           uint32_t arst_bit = 0, uint32_t arst_value = 0) {
    regs.insert(regs.end(), {trigger, trigger_bit, d, q, flags, arst, arst_bit, arst_value});
  }
  uint32_t memory(uint32_t width, uint32_t rows, uint32_t offset, std::vector<uint32_t> contents = {}) {
    uint32_t first = (uint32_t)meminit.size(), n = (width + 31) / 32;
    for (uint32_t i = 0; i < rows * n; i++) meminit.push_back(i < contents.size() ? contents[i] : 0);
    mems.insert(mems.end(), {width, rows, offset, first});
    return (uint32_t)mems.size() / 4 - 1;
  }
  void write_port(uint32_t memory_, uint32_t clock, uint32_t en, uint32_t addr, uint32_t data) {
    wps.insert(wps.end(), {memory_, clock, 0, 1, en, addr, data, 0});
  }
  // Format 4: port `port`'s data and enable (vectors).
  void driver(uint32_t port_, uint32_t data, uint32_t enable) { drivers.insert(drivers.end(), {port_, data, enable, 0}); }

  std::vector<uint8_t> image() const {
    const bool v2 = version == KVFPGA_FORMAT_BLOCKS || version == KVFPGA_FORMAT_TRISTATE;
    std::vector<uint8_t> out(v2 ? KVFPGA_HEADER_V2_BYTES : KVFPGA_HEADER_BYTES, 0);
    auto put = [&](const std::vector<uint32_t>& words) {
      size_t at = out.size();
      out.resize(at + words.size() * 4);
      if (!words.empty()) memcpy(&out[at], words.data(), words.size() * 4);
    };
    put(vectors);
    put(init);
    put(code);
    put(regs);
    put(mems);
    put(wps);
    put(meminit);
    put(ports);
    put(watches);
    out.insert(out.end(), names.begin(), names.end());
    while (out.size() % 4) out.push_back(0);
    if (v2) {
      put(blocks);
      put(params);
      uint32_t extension[2] = {(uint32_t)blocks.size() / 8, (uint32_t)params.size() / 4};
      memcpy(out.data() + 64, extension, 8);
    }
    if (version == KVFPGA_FORMAT_TRISTATE) put(drivers);
    uint32_t header[16] = {0};
    memcpy(header, "KBIT", 4);
    header[1] = version;
    header[2] = (uint32_t)out.size();
    header[4] = (uint32_t)init.size();
    header[5] = vector_count;
    header[6] = (uint32_t)code.size() / 8;
    header[7] = (uint32_t)regs.size() / 8;
    header[8] = (uint32_t)mems.size() / 4;
    header[9] = (uint32_t)wps.size() / 8;
    header[10] = (uint32_t)meminit.size();
    header[11] = port_count;
    header[12] = (uint32_t)watches.size() / 3;
    header[13] = (uint32_t)names.size();
    header[15] = version == KVFPGA_FORMAT_TRISTATE ? (uint32_t)drivers.size() / 4 : 0;
    memcpy(out.data(), header, 64);
    seal(out);
    return out;
  }

  static void seal(std::vector<uint8_t>& image) {
    uint32_t crc = kvfpga_crc32(image.data() + 16, (uint32_t)image.size() - 16);
    memcpy(image.data() + 12, &crc, 4);
  }
};

// ---- Running one ----

struct Fpga {
  std::vector<uint8_t> image;
  std::vector<uint64_t> arena;
  kvfpga* f = nullptr;
  kvfpga_error error = {};

  explicit Fpga(const Kbit& k) : image(k.image()) {
    uint32_t bytes = 0;
    int32_t s = kvfpga_measure(image.data(), (uint32_t)image.size(), &bytes, &error);
    TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, s, describe());
    arena.resize(bytes / 8 + 1);
    f = kvfpga_open(image.data(), (uint32_t)image.size(), arena.data(), bytes, &error);
    TEST_ASSERT_NOT_NULL_MESSAGE(f, describe());
  }
  const char* describe() {
    static char text[300];
    kvfpga_describe(&error, text, sizeof text);
    return text;
  }
  void set(uint32_t port, std::vector<uint32_t> words) {
    TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, kvfpga_set_input(f, port, words.data(), (uint32_t)words.size(), &error),
                                    describe());
  }
  void settle() { TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, kvfpga_settle(f, &error), describe()); }
  std::vector<uint32_t> read(uint32_t port) {
    kvfpga_signal_info info;
    TEST_ASSERT_EQUAL_INT32(KVFPGA_OK, kvfpga_port(f, port, &info));
    std::vector<uint32_t> words((info.width + 31) / 32);
    kvfpga_read(f, info.vector, words.data(), (uint32_t)words.size());
    return words;
  }
  uint32_t read32(uint32_t port) { return read(port)[0]; }
};

std::string hex(const std::vector<uint32_t>& w) {
  std::string s = "0x";
  char part[12];
  for (size_t i = w.size(); i-- > 0;) {
    snprintf(part, sizeof part, i + 1 == w.size() ? "%x" : "_%08x", (unsigned)w[i]);
    s += part;
  }
  return s;
}

void expect_words(const std::vector<uint32_t>& expected, const std::vector<uint32_t>& got, const char* what) {
  snprintf(message, sizeof message, "%s: expected %s, got %s", what, hex(expected).c_str(), hex(got).c_str());
  TEST_ASSERT_TRUE_MESSAGE(expected == got, message);
}

// One binary instruction y = op(a, b) at `width` bits (y of `wy` bits; 0 = width).
struct Binary {
  Kbit k;
  uint32_t a, b, y;
  Binary(uint8_t op, uint32_t width, uint32_t wy = 0, uint8_t flags = 0, uint32_t wb = 0, uint32_t p0 = 0) {
    a = k.input(width, "a");
    b = k.input(wb ? wb : width, "b");
    uint32_t vy = k.vec(wy ? wy : width);
    y = k.port(vy, 1, "y");
    k.op(op, vy, k.ports[a * 4], k.ports[b * 4], 0, flags, p0);
  }
};

std::vector<uint32_t> eval(uint8_t op, uint32_t width, std::vector<uint32_t> a, std::vector<uint32_t> b,
                           uint32_t wy = 0, uint8_t flags = 0, uint32_t wb = 0, uint32_t p0 = 0) {
  Binary t(op, width, wy, flags, wb, p0);
  Fpga f(t.k);
  f.set(t.a, a);
  f.set(t.b, b);
  f.settle();
  return f.read(t.y);
}

struct OpCase {
  uint8_t op;
  const char* name;
  uint32_t width;
  std::vector<uint32_t> a, b, y;
  uint8_t flags;
  uint32_t wy, wb, p0;
};

void run_cases(const OpCase* cases, size_t count) {
  for (size_t i = 0; i < count; i++) {
    const OpCase& c = cases[i];
    std::vector<uint32_t> got = eval(c.op, c.width, c.a, c.b, c.wy, c.flags, c.wb, c.p0);
    char what[160];
    snprintf(what, sizeof what, "%s at %u bits, a=%s b=%s (case %u)", c.name, (unsigned)c.width, hex(c.a).c_str(),
             hex(c.b).c_str(), (unsigned)i);
    expect_words(c.y, got, what);
  }
}

const uint8_t COPY = 0x01, EXT = 0x02, NOT = 0x10, AND = 0x11, OR = 0x12, XOR = 0x13, XNOR = 0x14, ADD = 0x20,
              SUB = 0x21, NEG = 0x22, MUL = 0x23, DIVU = 0x24, DIVS = 0x25, MODU = 0x26, MODS = 0x27,
              DIVFLOOR = 0x28, MODFLOOR = 0x29, EQ = 0x30, NE = 0x31, LTU = 0x32, LTS = 0x33, LEU = 0x34, LES = 0x35,
              REDAND = 0x40, REDOR = 0x41, REDXOR = 0x42, SHL = 0x50, SHRU = 0x51, SHRS = 0x52, SHIFT = 0x53,
              SEL = 0x54, MUX = 0x60, MEMRD = 0x70;
const uint32_t RISING = 1, HAS_ARST = 2, ARST_HIGH = 4, LATCH = 8;

// ---- Tests ----

void test_crc32_is_zlibs() {
  const char* check = "123456789";
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0xCBF43926u, kvfpga_crc32((const uint8_t*)check, 9), "CRC32 of \"123456789\"");
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0u, kvfpga_crc32((const uint8_t*)check, 0), "CRC32 of nothing");
}

void test_arithmetic_wraps_at_its_width_also_across_words() {
  const OpCase cases[] = {
      {ADD, "ADD", 8, {0xFF}, {0x01}, {0x00}, 0, 0, 0, 0},
      {ADD, "ADD", 33, {0xFFFFFFFF, 1}, {1, 0}, {0, 0}, 0, 0, 0, 0},
      {ADD, "ADD", 70, {0xFFFFFFFF, 0xFFFFFFFF, 0}, {1, 0, 0}, {0, 0, 1}, 0, 0, 0, 0},
      {SUB, "SUB", 8, {0x00}, {0x01}, {0xFF}, 0, 0, 0, 0},
      {SUB, "SUB", 70, {0, 0, 1}, {1, 0, 0}, {0xFFFFFFFF, 0xFFFFFFFF, 0}, 0, 0, 0, 0},
      {NEG, "NEG", 33, {1, 0}, {0, 0}, {0xFFFFFFFF, 1}, 0, 0, 0, 0},
      {MUL, "MUL", 8, {0x10}, {0x11}, {0x10}, 0, 0, 0, 0},
      {MUL, "MUL", 64, {0xFFFFFFFF, 0}, {0xFFFFFFFF, 0}, {0x00000001, 0xFFFFFFFE}, 0, 0, 0, 0},
      {MUL, "MUL", 96, {0, 1, 0}, {0, 1, 0}, {0, 0, 1}, 0, 0, 0, 0},
      {AND, "AND", 12, {0xF0F}, {0x3C3}, {0x303}, 0, 0, 0, 0},
      {OR, "OR", 12, {0xF00}, {0x00F}, {0xF0F}, 0, 0, 0, 0},
      {XOR, "XOR", 12, {0xFFF}, {0x0F0}, {0xF0F}, 0, 0, 0, 0},
      {XNOR, "XNOR", 12, {0xFFF}, {0x0F0}, {0x0F0}, 0, 0, 0, 0},
      {NOT, "NOT", 12, {0x0F0}, {0}, {0xF0F}, 0, 0, 0, 0},
  };
  run_cases(cases, sizeof cases / sizeof *cases);
}

void test_division_truncates_or_floors_and_by_zero_is_zero() {
  // 8 bits: -7 = 0xF9, 3, -3 = 0xFD, -128 = 0x80, -1 = 0xFF.
  const OpCase cases[] = {
      {DIVU, "DIVU", 8, {200}, {7}, {28}, 0, 0, 0, 0},
      {MODU, "MODU", 8, {200}, {7}, {4}, 0, 0, 0, 0},
      {DIVU, "DIVU", 8, {200}, {0}, {0}, 0, 0, 0, 0},
      {MODU, "MODU", 8, {200}, {0}, {0}, 0, 0, 0, 0},
      {DIVS, "DIVS", 8, {0xF9}, {3}, {0xFE}, 0, 0, 0, 0},         // -7 / 3 = -2
      {MODS, "MODS", 8, {0xF9}, {3}, {0xFF}, 0, 0, 0, 0},         // -7 rem 3 = -1
      {DIVFLOOR, "DIVFLOOR", 8, {0xF9}, {3}, {0xFD}, 0, 0, 0, 0}, // floor(-7 / 3) = -3
      {MODFLOOR, "MODFLOOR", 8, {0xF9}, {3}, {2}, 0, 0, 0, 0},    // -7 mod 3 = 2
      {MODFLOOR, "MODFLOOR", 8, {7}, {0xFD}, {0xFE}, 0, 0, 0, 0}, // 7 mod -3 = -2
      {DIVFLOOR, "DIVFLOOR", 8, {6}, {0xFD}, {0xFE}, 0, 0, 0, 0}, // 6 / -3 = -2 exactly
      {DIVS, "DIVS", 8, {0x80}, {0xFF}, {0x80}, 0, 0, 0, 0},      // -128 / -1 wraps to -128
      {DIVS, "DIVS", 8, {0x80}, {0}, {0}, 0, 0, 0, 0},
      {DIVU, "DIVU", 64, {0, 1}, {3, 0}, {0x55555555, 0}, 0, 0, 0, 0},
      {DIVU, "DIVU", 96, {0, 0, 1}, {0, 1, 0}, {0, 1, 0}, 0, 0, 0, 0},
      {MODU, "MODU", 96, {5, 0, 1}, {0, 1, 0}, {5, 0, 0}, 0, 0, 0, 0},
      {DIVS, "DIVS", 96, {0xFFFFFFF9, 0xFFFFFFFF, 0xFFFFFFFF}, {3, 0, 0}, {0xFFFFFFFE, 0xFFFFFFFF, 0xFFFFFFFF}, 0, 0, 0, 0},
      {MODFLOOR, "MODFLOOR", 96, {0xFFFFFFF9, 0xFFFFFFFF, 0xFFFFFFFF}, {3, 0, 0}, {2, 0, 0}, 0, 0, 0, 0},
  };
  run_cases(cases, sizeof cases / sizeof *cases);
}

void test_comparisons_and_reductions_give_one_bit() {
  const OpCase cases[] = {
      {EQ, "EQ", 70, {1, 2, 3}, {1, 2, 3}, {1}, 0, 1, 0, 0},
      {NE, "NE", 70, {1, 2, 3}, {1, 2, 2}, {1}, 0, 1, 0, 0},
      {LTU, "LTU", 8, {0x7F}, {0x80}, {1}, 0, 1, 0, 0},
      {LTS, "LTS", 8, {0x7F}, {0x80}, {0}, 0, 1, 0, 0},  // 127 < -128 is false
      {LTS, "LTS", 8, {0xFE}, {0xFF}, {1}, 0, 1, 0, 0},  // -2 < -1
      {LEU, "LEU", 8, {5}, {5}, {1}, 0, 1, 0, 0},
      {LES, "LES", 40, {0, 0x80}, {0, 0}, {1}, 0, 1, 0, 0},
      {REDAND, "REDAND", 33, {0xFFFFFFFF, 1}, {0}, {1}, 0, 1, 0, 0},
      {REDAND, "REDAND", 33, {0xFFFFFFFF, 0}, {0}, {0}, 0, 1, 0, 0},
      {REDOR, "REDOR", 33, {0, 1}, {0}, {1}, 0, 1, 0, 0},
      {REDXOR, "REDXOR", 33, {0x7, 1}, {0}, {0}, 0, 1, 0, 0},
  };
  run_cases(cases, sizeof cases / sizeof *cases);
}

void test_shifts_fill_and_saturate() {
  const OpCase cases[] = {
      {SHL, "SHL", 8, {0x81}, {1}, {0x02}, 0, 0, 8, 0},
      {SHRU, "SHRU", 8, {0x81}, {1}, {0x40}, 0, 0, 8, 0},
      {SHRS, "SHRS", 8, {0x81}, {1}, {0xC0}, 0, 0, 8, 0},
      {SHRS, "SHRS", 8, {0x81}, {200}, {0xFF}, 0, 0, 8, 0},
      {SHL, "SHL", 40, {1, 0}, {35}, {0, 8}, 0, 0, 8, 0},
      {SHRU, "SHRU", 40, {0, 0x80}, {39}, {1, 0}, 0, 0, 8, 0},
      {SHL, "SHL", 8, {0xFF}, {0, 0, 1}, {0}, 0, 0, 65, 0},  // an amount beyond 64 bits
      {SHIFT, "SHIFT", 8, {0x81}, {0xFE}, {0x04}, 1, 0, 8, 0},    // signed -2: left by 2
      {SHIFT, "SHIFT", 8, {0x81}, {0x02}, {0x20}, 1, 0, 8, 0},    // +2: right, zero fill
      {SHIFT, "SHIFT", 8, {0x81}, {0x02}, {0xE0}, 3, 0, 8, 0},    // +2: right, sign fill
      {SHIFT, "SHIFT", 8, {0x81}, {0xFE}, {0x00}, 0, 0, 8, 0},    // unsigned 254: right by 254
  };
  run_cases(cases, sizeof cases / sizeof *cases);
}

void test_select_reads_a_slice_and_zero_outside() {
  const OpCase cases[] = {
      {SEL, "SEL (stride 4)", 16, {0xABCD}, {2}, {0xB}, 0, 4, 2, 4},
      {SEL, "SEL (stride 4, top slice)", 16, {0xABCD}, {3}, {0xA}, 0, 4, 2, 4},
      {SEL, "SEL (stride 4, out of range)", 16, {0xABCD}, {4}, {0x0}, 0, 4, 3, 4},
      {SEL, "SEL (stride 1, partly outside)", 16, {0xABCD}, {14}, {0x2}, 0, 4, 4, 1},
      {SEL, "SEL (signed -1)", 16, {0xABCD}, {0xF}, {0xA}, 1, 4, 4, 1},  // bit -1 is 0
      {SEL, "SEL across words", 64, {0x89ABCDEF, 0x01234567}, {7}, {0x78}, 0, 8, 4, 4},
  };
  run_cases(cases, sizeof cases / sizeof *cases);
}

void test_copy_ext_and_mux_move_bits() {
  Kbit k;
  uint32_t a = k.input(40, "a"), s = k.input(1, "s");
  uint32_t va = k.ports[a * 4], vs = k.ports[s * 4];
  uint32_t cat = k.vec(70, {0, 0, 0x30});  // bits 64..69 hold 0b110000 from the initial image (constants)
  k.op(COPY, cat, va, 0, 0, 0, 30, 4, 34);  // cat[30..63] = a[4..37]
  uint32_t sext = k.vec(70), zext = k.vec(70), cut = k.vec(5);
  k.op(EXT, sext, va, 0, 0, 1);
  k.op(EXT, zext, va);
  k.op(EXT, cut, va);
  uint32_t m = k.vec(70);
  k.op(MUX, m, sext, zext, vs);
  uint32_t o_cat = k.port(cat, 1, "cat"), o_sext = k.port(sext, 1, "sext"), o_zext = k.port(zext, 1, "zext"),
           o_cut = k.port(cut, 1, "cut"), o_m = k.port(m, 1, "m");
  Fpga f(k);
  f.set(a, {0x12345678, 0x9A});  // bit 39 set: negative at 40 bits
  f.set(s, {0});
  f.settle();
  expect_words({0xC0000000u, 0x6848D159u, 0x30}, f.read(o_cat), "COPY a[4..37] to bit 30");
  expect_words({0x12345678, 0xFFFFFF9A, 0x3F}, f.read(o_sext), "EXT signed 40 → 70");
  expect_words({0x12345678, 0x9A, 0}, f.read(o_zext), "EXT unsigned 40 → 70");
  expect_words({0x18}, f.read(o_cut), "EXT 40 → 5");
  expect_words(f.read(o_sext), f.read(o_m), "MUX with s = 0 takes a (sext)");
  f.set(s, {1});
  f.settle();
  expect_words(f.read(o_zext), f.read(o_m), "MUX with s = 1 takes b (zext)");
}

// d1 = in, d2 = q1 on the same clock: both sample before either changes (an FPGA's shift register).
void test_flip_flops_sample_together_on_their_edge() {
  Kbit k;
  uint32_t clk = k.input(1, "clk"), in = k.input(4, "in");
  uint32_t q1 = k.vec(4), q2 = k.vec(4, {0x5});
  uint32_t vclk = k.ports[clk * 4], vin = k.ports[in * 4];
  k.reg(vclk, 0, vin, q1, RISING);
  k.reg(vclk, 0, q1, q2, RISING);
  uint32_t o1 = k.port(q1, 1, "q1"), o2 = k.port(q2, 1, "q2");
  Fpga f(k);
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0x5, f.read32(o2), "q2 starts at its initial value");
  f.set(in, {0xA});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0, f.read32(o1), "no edge yet: q1 keeps 0");
  f.set(clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0xA, f.read32(o1), "after the rising edge q1 = in");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0, f.read32(o2), "and q2 = the old q1, not the new one");
  f.set(clk, {0});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0, f.read32(o2), "a falling edge does nothing to rising flip-flops");
  f.set(clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0xA, f.read32(o2), "second edge: q2 = 0xA");
  snprintf(message, sizeof message, "two edges of two flip-flops: expected 4 captures, got %llu",
           (unsigned long long)kvfpga_edges(f.f));
  TEST_ASSERT_TRUE_MESSAGE(kvfpga_edges(f.f) == 4, message);
  TEST_ASSERT_EQUAL_INT32(KVFPGA_OK, kvfpga_reset(f.f, &f.error));
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0x5, f.read32(o2), "reset brings back the initial value");
  TEST_ASSERT_TRUE_MESSAGE(kvfpga_edges(f.f) == 0, "reset clears the edge count");
}

// A clock that is 1 at power-up has not risen: kvfpga_power_up() takes the inputs without an edge; the next settle does.
void test_power_up_inputs_are_not_edges() {
  Kbit k;
  uint32_t clk = k.input(1, "clk"), in = k.input(4, "in");
  uint32_t q = k.vec(4);
  k.reg(k.ports[clk * 4], 0, k.ports[in * 4], q, RISING);
  uint32_t out = k.port(q, 1, "q");
  Fpga f(k);
  f.set(clk, {1});
  f.set(in, {0x9});
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, kvfpga_power_up(f.f, &f.error), f.describe());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0, f.read32(out), "clk = 1 at power-up is not a rising edge: q keeps 0");
  TEST_ASSERT_TRUE_MESSAGE(kvfpga_edges(f.f) == 0, "power-up takes no capture");
  f.set(clk, {0});
  f.settle();
  f.set(clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0x9, f.read32(out), "the first real rising edge captures in");
  TEST_ASSERT_EQUAL_INT32(KVFPGA_OK, kvfpga_reset(f.f, &f.error));
  f.set(clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0x0, f.read32(out), "after reset in is 0 again; with settle, 0 -> 1 is an edge");
  TEST_ASSERT_TRUE_MESSAGE(kvfpga_edges(f.f) == 1, "settle after reset takes the edge that power-up would not");
}

// q = 0 while rst = 1, whatever the clock; counting resumes when it drops.
void test_asynchronous_reset_wins_over_the_clock() {
  Kbit k;
  uint32_t clk = k.input(1, "clk"), rst = k.input(1, "rst");
  uint32_t q = k.vec(8), d = k.vec(8), one = k.vec(8, {1}), reset_value = k.vec(8, {0x3C});
  k.op(ADD, d, q, one);
  k.reg(k.ports[clk * 4], 0, d, q, RISING | HAS_ARST | ARST_HIGH, k.ports[rst * 4], 0, reset_value);
  uint32_t out = k.port(q, 1, "q");
  Fpga f(k);
  for (int i = 0; i < 3; i++) {
    f.set(clk, {1});
    f.settle();
    f.set(clk, {0});
    f.settle();
  }
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(3, f.read32(out), "three edges count to 3");
  f.set(rst, {1});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0x3C, f.read32(out), "rst = 1 loads the reset value at once, without an edge");
  f.set(clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0x3C, f.read32(out), "an edge during the reset changes nothing");
  f.set(clk, {0});
  f.set(rst, {0});
  f.settle();
  f.set(clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0x3D, f.read32(out), "after the reset the count goes on");
}

void test_latch_follows_while_enabled_and_holds_after() {
  Kbit k;
  uint32_t en = k.input(1, "en"), d = k.input(4, "d");
  uint32_t q = k.vec(4);
  k.reg(k.ports[en * 4], 0, k.ports[d * 4], q, LATCH | RISING);
  uint32_t out = k.port(q, 1, "q");
  Fpga f(k);
  f.set(d, {7});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0, f.read32(out), "closed latch keeps 0");
  f.set(en, {1});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(7, f.read32(out), "open latch follows d");
  f.set(d, {9});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(9, f.read32(out), "and keeps following");
  f.set(en, {0});
  f.set(d, {2});
  f.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(9, f.read32(out), "closed again: holds 9");
}

// Each flip-flop toggles on the falling edge of the one before: a 4-bit ripple counter settles in one call.
void test_ripple_clocks_settle_in_one_call() {
  Kbit k;
  uint32_t clk = k.input(1, "clk");
  uint32_t q[4], nq[4];
  for (int i = 0; i < 4; i++) q[i] = k.vec(1), nq[i] = k.vec(1);
  for (int i = 0; i < 4; i++) {
    k.op(NOT, nq[i], q[i]);
    k.reg(i == 0 ? k.ports[clk * 4] : q[i - 1], 0, nq[i], q[i], 0 /* falling */);
  }
  uint32_t count = k.vec(4);
  for (int i = 0; i < 4; i++) k.op(COPY, count, q[i], 0, 0, 0, (uint32_t)i, 0, 1);
  uint32_t out = k.port(count, 1, "count");
  Fpga f(k);
  for (uint32_t n = 1; n <= 20; n++) {
    f.set(clk, {1});
    f.settle();
    f.set(clk, {0});
    f.settle();
    snprintf(message, sizeof message, "after %u falling edges", (unsigned)n);
    TEST_ASSERT_EQUAL_UINT32_MESSAGE(n % 16, f.read32(out), message);
  }
}

// A transparent latch whose d is its own q inverted never settles: the core stops and names it.
void test_a_latch_feeding_itself_inverted_is_an_oscillation() {
  Kbit k;
  uint32_t go = k.input(1, "go");
  uint32_t q = k.vec(1), nq = k.vec(1);
  k.op(NOT, nq, q);
  k.reg(k.ports[go * 4], 0, nq, q, LATCH | RISING);
  k.port(q, 1, "q");
  Fpga f(k);
  f.set(go, {1});
  int32_t s = kvfpga_settle(f.f, &f.error);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_OSCILLATION, s, f.describe());
  snprintf(message, sizeof message, "the message names the latch: %s", f.describe());
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(f.describe(), "register 0 changed last"), message);
}

void test_memory_writes_on_the_edge_by_enable_mask_and_reads_at_once() {
  Kbit k;
  uint32_t clk = k.input(1, "clk"), en = k.input(16, "en"), wa = k.input(4, "wa"), wd = k.input(16, "wd"),
           ra = k.input(4, "ra");
  uint32_t mem = k.memory(16, 4, 2, {0x1111, 0x2222, 0x3333, 0x4444});  // addresses 2..5
  k.write_port(mem, k.ports[clk * 4], k.ports[en * 4], k.ports[wa * 4], k.ports[wd * 4]);
  uint32_t rd = k.vec(16);
  k.op(MEMRD, rd, k.ports[ra * 4], 0, 0, 0, mem);
  uint32_t out = k.port(rd, 1, "rd");
  Fpga f(k);
  struct Read { uint32_t addr, value; const char* what; } reads[] = {
      {2, 0x1111, "row 0 from the initial image"}, {5, 0x4444, "last row"}, {1, 0, "below the offset reads 0"},
      {6, 0, "past the rows reads 0"}};
  for (const auto& r : reads) {
    f.set(ra, {r.addr});
    f.settle();
    TEST_ASSERT_EQUAL_HEX32_MESSAGE(r.value, f.read32(out), r.what);
  }
  f.set(ra, {3});
  f.set(wa, {3});
  f.set(wd, {0xABCD});
  f.set(en, {0x00FF});
  f.settle();
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0x2222, f.read32(out), "no edge: nothing written");
  f.set(clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0x22CD, f.read32(out), "the edge writes the enabled low byte only");
  f.set(clk, {0});
  f.set(wa, {9});
  f.set(en, {0xFFFF});
  f.settle();
  f.set(clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0x22CD, f.read32(out), "a write out of range changes nothing");
}

void expect_refused(std::vector<uint8_t> image, int32_t code, const char* words, const char* what) {
  kvfpga_error e = {};
  uint32_t bytes = 0;
  int32_t s = kvfpga_measure(image.data(), (uint32_t)image.size(), &bytes, &e);
  char text[300];
  kvfpga_describe(&e, text, sizeof text);
  snprintf(message, sizeof message, "%s: expected code %d, got %d (%s)", what, (int)code, (int)s, text);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(code, s, message);
  snprintf(message, sizeof message, "%s: the message should say \"%s\"; it says \"%s\"", what, words, text);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(text, words), message);
}

Kbit small_adder() {
  Kbit k;
  uint32_t a = k.input(8, "a"), b = k.input(8, "b");
  uint32_t y = k.vec(8);
  k.op(ADD, y, k.ports[a * 4], k.ports[b * 4]);
  k.port(y, 1, "y");
  return k;
}

void test_damaged_or_foreign_images_are_refused_with_their_cause() {
  std::vector<uint8_t> good = small_adder().image();
  expect_refused(std::vector<uint8_t>(good.begin(), good.begin() + 20), KVFPGA_E_SHORT, "it needs 64",
                 "20 bytes");
  std::vector<uint8_t> cut(good.begin(), good.end() - 4);
  expect_refused(cut, KVFPGA_E_SHORT, "cut short", "4 bytes missing");
  std::vector<uint8_t> magic = good;
  magic[0] = 'X';
  expect_refused(magic, KVFPGA_E_MAGIC, "not a Kmila bitstream", "wrong magic");
  std::vector<uint8_t> version = good;
  version[4] = 3;  // HW-E6: format 2 (the board's blocks) is now run; 3 is the first one it does not know
  expect_refused(version, KVFPGA_E_VERSION, "format 3", "format 3");
  std::vector<uint8_t> damaged = good;
  damaged[70] ^= 0x10;
  expect_refused(damaged, KVFPGA_E_CRC, "damaged", "one flipped bit");
  std::vector<uint8_t> layout = good;
  layout[16 + 4 * 2] += 1;  // one more instruction than the file holds (header word 6)
  Kbit::seal(layout);
  expect_refused(layout, KVFPGA_E_LAYOUT, "sections end at byte", "instruction count off by one");
  std::vector<uint8_t> shifted(good.size() + 1);
  memcpy(shifted.data() + 1, good.data(), good.size());
  kvfpga_error e = {};
  uint32_t bytes = 0;
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_ALIGN, kvfpga_measure(shifted.data() + 1, (uint32_t)good.size(), &bytes, &e),
                                  "an image at an odd address");
}

void test_bad_elements_are_refused_naming_the_element_and_field() {
  {
    Kbit k = small_adder();
    k.code[0] = 0x99;
    expect_refused(k.image(), KVFPGA_E_OPCODE, "instruction 0 (?): unknown operation 0x99", "unknown operation");
  }
  {
    Kbit k = small_adder();
    k.code[3] = 40;  // b
    expect_refused(k.image(), KVFPGA_E_OPERAND, "instruction 0 (ADD): its b is number 40, but there are 3",
                   "b out of range");
  }
  {
    Kbit k = small_adder();
    uint32_t wide = k.vec(16);
    k.code[3] = wide;
    expect_refused(k.image(), KVFPGA_E_WIDTH, "instruction 0 (ADD): its b has width 16; it must be 8", "b too wide");
  }
  {
    Kbit k = small_adder();
    k.code[1] = k.code[2];  // y = a
    expect_refused(k.image(), KVFPGA_E_OVERLAP, "writes y over the words of its operand a", "y over a");
  }
  {
    Kbit k = small_adder();
    k.op(COPY, k.code[1] /* y */, k.code[2], 0, 0, 0, 4, 0, 8);
    expect_refused(k.image(), KVFPGA_E_BITFIELD, "instruction 1 (COPY): bit 12 of its y is past its width, 8",
                   "copy past y");
  }
  {
    Kbit k = small_adder();
    uint32_t q = k.vec(4);
    k.reg(k.code[2], 9, k.code[2], q, RISING);
    expect_refused(k.image(), KVFPGA_E_BITFIELD, "register 0: bit 9 of its clock/enable is past its width, 8",
                   "clock bit 9 of 8");
  }
  {
    Kbit k = small_adder();
    k.memory(8, 4, 0);
    k.mems[3] = 2;  // first word: rows 2..5 of a 4-word area
    expect_refused(k.image(), KVFPGA_E_MEMORY, "memory 0 has no rows or no width, or ends at word 6", "memory past");
  }
  {
    Kbit k = small_adder();
    k.ports[2] = 50;  // name offset of port 0
    expect_refused(k.image(), KVFPGA_E_NAME, "port 0: its name ends at byte 51", "name past the names");
  }
}

// A UART-like block: what it drives (rx_valid, 1 bit) comes into the design, which answers tx_valid = not rx_valid.
Kbit with_a_block() {
  Kbit k;
  k.version = KVFPGA_FORMAT_BLOCKS;
  uint32_t rx = k.port(k.vec(1), KVFPGA_DIR_FROM_BLOCK, "rx_valid");
  uint32_t tx = k.port(k.vec(1), KVFPGA_DIR_TO_BLOCK, "tx_valid");
  k.op(0x10, 1, 0);  // NOT: vector 1 (tx_valid) = not vector 0 (rx_valid)
  k.block("kmila_uart", "u_uart", rx, 2);
  k.param("BAUD", KVFPGA_PARAM_NUMBER, 115200, 0);
  uint32_t text = k.name("kmila");
  k.param("NAME", KVFPGA_PARAM_TEXT, text, 5);
  k.param("tx", KVFPGA_PARAM_PIN, 4, KVFPGA_PIN_PULL_UP);
  return k;
}

void test_a_blocks_ports_are_written_and_read_by_the_host() {
  Fpga fpga(with_a_block());
  TEST_ASSERT_EQUAL_UINT32(1, kvfpga_block_count(fpga.f));
  kvfpga_block_info b;
  TEST_ASSERT_EQUAL_INT32(KVFPGA_OK, kvfpga_block(fpga.f, 0, &b));
  snprintf(message, sizeof message, "block 0: %.*s %.*s, ports %u+%u, params %u+%u", (int)b.type_len, b.type,
           (int)b.name_len, b.name, (unsigned)b.first_port, (unsigned)b.port_count, (unsigned)b.first_param,
           (unsigned)b.param_count);
  TEST_ASSERT_TRUE_MESSAGE(b.type_len == 10 && memcmp(b.type, "kmila_uart", 10) == 0 && b.name_len == 6 &&
                               b.first_port == 0 && b.port_count == 2 && b.first_param == 0 && b.param_count == 3,
                           message);
  kvfpga_param_info p[3];
  for (uint32_t i = 0; i < 3; i++) TEST_ASSERT_EQUAL_INT32(KVFPGA_OK, kvfpga_param(fpga.f, i, &p[i]));
  snprintf(message, sizeof message, "params: %d=%lld, %d %.*s, %d gpio %lld flags %u", (int)p[0].kind,
           (long long)p[0].value, (int)p[1].kind, (int)p[1].text_len, p[1].text, (int)p[2].kind, (long long)p[2].value,
           (unsigned)p[2].flags);
  TEST_ASSERT_TRUE_MESSAGE(p[0].kind == KVFPGA_PARAM_NUMBER && p[0].value == 115200 && p[1].kind == KVFPGA_PARAM_TEXT &&
                               p[1].text_len == 5 && memcmp(p[1].text, "kmila", 5) == 0 &&
                               p[2].kind == KVFPGA_PARAM_PIN && p[2].value == 4 && p[2].flags == KVFPGA_PIN_PULL_UP,
                           message);
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(1, fpga.read32(1), "rx_valid 0 at power-up: tx_valid = 1");
  fpga.set(0, {1});
  fpga.settle();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0, fpga.read32(1), "the host wrote rx_valid = 1: tx_valid = 0");
  uint32_t one = 1;
  TEST_ASSERT_EQUAL_INT32(KVFPGA_E_DIRECTION, kvfpga_set_input(fpga.f, 1, &one, 1, &fpga.error));
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(fpga.describe(), "port 1 is what the design drives into a block"), fpga.describe());
}

void test_bad_blocks_are_refused_naming_the_block_or_port() {
  {
    Kbit k = with_a_block();
    k.blocks[5] = 1;  // the block lists only rx_valid: tx_valid has a block's direction and no block
    expect_refused(k.image(), KVFPGA_E_BLOCK_PORT, "port 1 has a block's direction (4), but no block lists it",
                   "a block port no block lists");
  }
  {
    Kbit k = with_a_block();
    k.port(k.vec(1), KVFPGA_DIR_INPUT, "plain");
    k.blocks[5] = 3;  // the block also claims the plain input
    expect_refused(k.image(), KVFPGA_E_BLOCK_PORT, "block 0 lists port 2, which is not one of a block's ports",
                   "a block over a plain port");
  }
  {
    Kbit k = with_a_block();
    k.blocks[7] = 5;  // five parameters; there are three
    expect_refused(k.image(), KVFPGA_E_OPERAND, "block 0: its parameters end at number 5, but there are 3",
                   "parameters past the section");
  }
  {
    Kbit k = with_a_block();
    k.params[6] = 500;  // the text parameter's offset
    expect_refused(k.image(), KVFPGA_E_NAME, "block parameter 1: its text ends at byte 505", "text past the names");
  }
  {
    Kbit k = with_a_block();
    k.version = KVFPGA_FORMAT_VERSION;  // format 1 has no blocks: a block's direction is out of its range
    k.blocks.clear();
    k.params.clear();
    expect_refused(k.image(), KVFPGA_E_OPERAND, "port 0: its direction is number 3, but there are 2",
                   "a block's direction in format 1");
  }
}

void test_a_format_the_firmware_does_not_run_says_what_to_do() {
  char text[300];
  kvfpga_error blocks = {KVFPGA_E_VERSION, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, 0, KVFPGA_FORMAT_VERSION, KVFPGA_FORMAT_BLOCKS};
  kvfpga_describe(&blocks, text, sizeof text);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(text, "its design uses the board's blocks"), text);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(text, "flash this Kmila's firmware"), text);
}

// ---- The blocks' edge logic (kvfpga_blocks.h) ----

// A transport in memory: what the block receives comes from `incoming` (packets), what it sends lands in `sent`;
// `busy` refuses that many sends first.
struct Wire {
  std::vector<std::vector<uint8_t>> incoming, sent;
  int busy = 0;
  static uint32_t send(void* u, uint32_t, const uint8_t* d, uint32_t n, const uint8_t*) {
    Wire* w = static_cast<Wire*>(u);
    if (w->busy > 0) return w->busy--, 0u;
    w->sent.emplace_back(d, d + n);
    return 1;
  }
  static uint32_t receive(void* u, uint32_t, uint8_t* d, uint32_t cap, uint8_t*) {
    Wire* w = static_cast<Wire*>(u);
    if (w->incoming.empty()) return 0;
    std::vector<uint8_t> p = w->incoming.front();
    w->incoming.erase(w->incoming.begin());
    uint32_t n = (uint32_t)p.size() < cap ? (uint32_t)p.size() : cap;
    memcpy(d, p.data(), n);
    return n;
  }
  kvfpga_block_io io() { return {this, &Wire::send, &Wire::receive, nullptr, nullptr}; }
};

// An echo through a block: tx_* = rx_* and rx_ready = tx_ready (the UART, or with `last` the UDP), and `seen`, a
// flip-flop of rx_valid. Port 0 is clk.
Kbit echo(const char* type, bool last) {
  Kbit k;
  k.version = KVFPGA_FORMAT_BLOCKS;
  k.input(1, "clk");
  const uint32_t to = KVFPGA_DIR_TO_BLOCK, from = KVFPGA_DIR_FROM_BLOCK;
  uint32_t txd = k.vec(8), txl = last ? k.vec(1) : 0, txv = k.vec(1), txr = k.vec(1), rxd = k.vec(8), rxl = last ? k.vec(1) : 0,
           rxv = k.vec(1), rxr = k.vec(1), tail = k.vec(1);
  uint32_t first = k.port(txd, to, "u.tx_data");
  if (last) k.port(txl, to, "u.tx_last");
  k.port(txv, to, "u.tx_valid");
  k.port(txr, from, "u.tx_ready");
  k.port(rxd, from, "u.rx_data");
  if (last) k.port(rxl, from, "u.rx_last");
  k.port(rxv, from, "u.rx_valid");
  k.port(rxr, to, "u.rx_ready");
  k.port(tail, from, last ? "u.link_up" : "u.rx_overrun");
  k.op(0x02, txd, rxd);
  if (last) k.op(0x02, txl, rxl);
  k.op(0x02, txv, rxv);
  k.op(0x02, rxr, txr);
  uint32_t seen = k.vec(1);
  k.reg(0, 0, rxv, seen, 1);
  k.port(seen, KVFPGA_DIR_OUTPUT, "seen");
  k.block(type, "u", first, last ? 9 : 7);
  return k;
}

struct WithBlocks {
  Fpga fpga;
  std::vector<uint64_t> arena;
  kvfpga_blocks* b = nullptr;
  explicit WithBlocks(const Kbit& k) : fpga(k) {
    arena.resize(kvfpga_blocks_measure(fpga.f) / 8 + 1);
    b = kvfpga_blocks_open(fpga.f, arena.data(), (uint32_t)arena.size() * 8, &fpga.error);
    TEST_ASSERT_NOT_NULL_MESSAGE(b, fpga.describe());
    fpga.settle();
  }
  // One clock cycle, the way the board and the PC run it (kvfpga_blocks_edge, then the falling edge).
  void cycle(Wire& w) {
    kvfpga_block_io io = w.io();
    TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, kvfpga_blocks_edge(b, 0, &io, &fpga.error), fpga.describe());
    fpga.set(0, {0});
    fpga.settle();
  }
};

std::string text(const std::vector<uint8_t>& bytes) { return std::string(bytes.begin(), bytes.end()); }

void test_a_uart_echo_sends_back_each_byte_in_order() {
  WithBlocks d(echo("kmila_uart", false));
  Wire w;
  w.incoming = {{'K', 'm', 'i'}, {'l', 'a'}};
  for (int i = 0; i < 12; i++) d.cycle(w);
  std::string got;
  for (auto& p : w.sent) {
    TEST_ASSERT_EQUAL_UINT32_MESSAGE(1, p.size(), "the UART sends one byte per send");
    got += text(p);
  }
  TEST_ASSERT_EQUAL_STRING_MESSAGE("Kmila", got.c_str(), "the bytes received, echoed in order");
}

void test_a_blocks_output_changes_with_the_edge_like_a_register() {
  WithBlocks d(echo("kmila_uart", false));
  Wire w;
  w.incoming = {{'x'}};
  d.cycle(w);  // the block shows 'x' (rx_valid 1) with this edge; the design's flip-flop saw rx_valid 0 at it
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(1, d.fpga.read32(5), "rx_valid (port 5) after the first edge");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0, d.fpga.read32(8), "seen: at the edge where rx_valid rose, the design saw 0 (D-HW31)");
  d.cycle(w);
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(1, d.fpga.read32(8), "seen: rx_valid reaches the design at the next edge");
}

void test_a_busy_transport_holds_tx_ready_low_and_loses_nothing() {
  WithBlocks d(echo("kmila_uart", false));
  Wire w;
  w.incoming = {{'a', 'b', 'c'}};
  w.busy = 3;
  for (int i = 0; i < 16; i++) d.cycle(w);
  std::string got;
  for (auto& p : w.sent) got += text(p);
  TEST_ASSERT_EQUAL_STRING_MESSAGE("abc", got.c_str(), "three refused sends later, every byte once and in order");
}

void test_packets_keep_their_bounds_with_last() {
  WithBlocks d(echo("kmila_udp", true));
  Wire w;
  w.incoming = {{'h', 'o', 'l', 'a'}, {'!'}};
  for (int i = 0; i < 12; i++) d.cycle(w);
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(2, w.sent.size(), "two packets in, two packets out");
  TEST_ASSERT_EQUAL_STRING_MESSAGE("hola", text(w.sent[0]).c_str(), "the first packet, whole");
  TEST_ASSERT_EQUAL_STRING_MESSAGE("!", text(w.sent[1]).c_str(), "the second packet, one byte");
}

void test_a_block_the_core_does_not_know_is_refused_naming_it() {
  Kbit wrong_type = echo("kmila_uart", false);
  wrong_type.names.replace(wrong_type.names.find("kmila_uart"), 10, "kmila_uarx");
  Fpga a(wrong_type);
  std::vector<uint64_t> arena(64);
  TEST_ASSERT_NULL(kvfpga_blocks_open(a.f, arena.data(), 512, &a.error));
  TEST_ASSERT_EQUAL_INT32(KVFPGA_E_BLOCK_TYPE, a.error.code);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(a.describe(), "block 0 is of a type this core does not run (it runs kmila_pwm, kmila_uart"),
                               a.describe());
  Fpga b(with_a_block());  // a kmila_uart with two ports
  std::vector<uint64_t> arena2(kvfpga_blocks_measure(b.f) / 8 + 1);
  TEST_ASSERT_NULL(kvfpga_blocks_open(b.f, arena2.data(), (uint32_t)arena2.size() * 8, &b.error));
  TEST_ASSERT_EQUAL_INT32(KVFPGA_E_BLOCK_SHAPE, b.error.code);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(b.describe(), "block 0 has 2 ports; its type kmila_uart has 7"), b.describe());
}

void test_arena_and_ports_are_checked_at_use() {
  std::vector<uint8_t> image = small_adder().image();
  kvfpga_error e = {};
  uint32_t bytes = 0;
  TEST_ASSERT_EQUAL_INT32(KVFPGA_OK, kvfpga_measure(image.data(), (uint32_t)image.size(), &bytes, &e));
  std::vector<uint64_t> arena(bytes / 8 + 1);
  TEST_ASSERT_NULL(kvfpga_open(image.data(), (uint32_t)image.size(), arena.data(), bytes - 8, &e));
  char text[200];
  kvfpga_describe(&e, text, sizeof text);
  snprintf(message, sizeof message, "a small arena: %s", text);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_ARENA, e.code, message);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(text, "needs"), message);
  kvfpga* f = kvfpga_open(image.data(), (uint32_t)image.size(), arena.data(), bytes, &e);
  TEST_ASSERT_NOT_NULL(f);
  uint32_t one = 1;
  TEST_ASSERT_EQUAL_INT32(KVFPGA_E_DIRECTION, kvfpga_set_input(f, 2, &one, 1, &e));
  kvfpga_describe(&e, text, sizeof text);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(text, "port 2 is an output"), text);
  TEST_ASSERT_EQUAL_INT32(KVFPGA_E_PORT, kvfpga_set_input(f, 7, &one, 1, &e));
  kvfpga_describe(&e, text, sizeof text);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(text, "port 7 does not exist: the design has 3 ports"), text);
}

// ---- Recording and replay (HW-E7, kvfpga_record.h) ----

void test_crc32_update_continues_a_crc() {
  const uint8_t* check = (const uint8_t*)"123456789";
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0xCBF43926u, kvfpga_crc32_update(kvfpga_crc32(check, 4), check + 4, 5),
                                  "CRC32 of \"1234\" continued with \"56789\" is the CRC32 of \"123456789\"");
}

// A run driven the way FpgaRunner and `fpga sim` drive one, with each step recorded; the stream drained as it grows.
struct Recorded {
  Fpga& fpga;
  std::vector<uint64_t> block_arena, arena;
  kvfpga_blocks* b = nullptr;
  kvfpga_recorder* r = nullptr;
  std::vector<uint8_t> stream;
  bool drain = true;
  Recorded(Fpga& f, uint32_t buffer, uint32_t check_every) : fpga(f) {
    if (uint32_t n = kvfpga_blocks_measure(f.f)) {
      block_arena.resize(n / 8 + 1);
      b = kvfpga_blocks_open(f.f, block_arena.data(), (uint32_t)block_arena.size() * 8, &f.error);
      TEST_ASSERT_NOT_NULL_MESSAGE(b, f.describe());
    }
    arena.resize(kvfpga_recorder_measure(f.f, buffer) / 8 + 1);
    kvfpga_record_info info = {kvfpga_crc32(f.image.data(), (uint32_t)f.image.size()), 0, check_every, 0, {}};
    r = kvfpga_recorder_open(f.f, arena.data(), (uint32_t)arena.size() * 8, buffer, &info, &f.error);
    TEST_ASSERT_NOT_NULL_MESSAGE(r, f.describe());
    f.set(0, {0});  // the clock low, as the hosts start: not recorded, the replay does it too
  }
  void input(uint32_t port, std::vector<uint32_t> words) {
    fpga.set(port, words);
    kvfpga_recorder_input(r, port, words.data(), (uint32_t)words.size());
  }
  void after() {
    kvfpga_recorder_settled(r);
    if (drain) take();
  }
  void take() {
    uint8_t chunk[97];  // an odd size: records cross chunks
    uint32_t n = 0;
    kvfpga_error e = {};
    while (kvfpga_recorder_read(r, stream.size(), chunk, sizeof chunk, &n, &e) == KVFPGA_OK && n)
      stream.insert(stream.end(), chunk, chunk + n);
  }
  void power_up() {
    kvfpga_recorder_step(r, KVFPGA_STEP_POWER_UP);
    TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, kvfpga_power_up(fpga.f, &fpga.error), fpga.describe());
    after();
  }
  void settle() {
    kvfpga_recorder_step(r, KVFPGA_STEP_SETTLE);
    fpga.settle();
    after();
  }
  void cycle(Wire* w = nullptr) {
    kvfpga_recorder_step(r, KVFPGA_STEP_RISE);
    if (b) {
      kvfpga_block_io io = w ? w->io() : kvfpga_block_io{};
      TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, kvfpga_blocks_edge(b, 0, kvfpga_recorder_io(r, &io), &fpga.error), fpga.describe());
    } else {
      fpga.set(0, {1});
      fpga.settle();
    }
    after();
    kvfpga_recorder_step(r, KVFPGA_STEP_FALL);
    fpga.set(0, {0});
    fpga.settle();
    after();
  }
  void end() {
    kvfpga_recorder_end(r);
    take();
  }
};

struct Replayed {
  Fpga fpga;
  std::vector<uint64_t> arena;
  kvfpga_replay_report report = {};
  uint32_t steps = 0;
  explicit Replayed(const Kbit& k) : fpga(k) { arena.resize(kvfpga_replay_measure(fpga.f) / 8 + 1); }
  static void on_step(void* user, uint64_t, uint32_t) { static_cast<Replayed*>(user)->steps++; }
  int32_t run(const std::vector<uint8_t>& stream, uint32_t kbit_crc) {
    return kvfpga_replay(fpga.f, arena.data(), (uint32_t)arena.size() * 8, kbit_crc, stream.data(), (uint32_t)stream.size(),
                         &Replayed::on_step, this, &report, &fpga.error);
  }
  int32_t run(const std::vector<uint8_t>& stream) {
    return run(stream, kvfpga_crc32(fpga.image.data(), (uint32_t)fpga.image.size()));
  }
};

// Every port of both designs, the same.
void same_ports(Fpga& a, Fpga& b, const char* when) {
  for (uint32_t p = 0; p < kvfpga_port_count(a.f); p++) {
    char what[120];
    snprintf(what, sizeof what, "%s: port %lu after the replay as after the run", when, (unsigned long)p);
    TEST_ASSERT_EQUAL_STRING_MESSAGE(hex(a.read(p)).c_str(), hex(b.read(p)).c_str(), what);
  }
}

std::vector<uint8_t> record_uart_echo(Fpga& run, uint32_t check_every, int cycles) {
  Recorded rec(run, 4096, check_every);
  Wire w;
  w.incoming = {{'K', 'm', 'i', 'l', 'a'}, {'!'}};
  w.busy = 2;  // two refused sends: their retries are recorded and replayed too
  rec.power_up();
  for (int i = 0; i < cycles; i++) rec.cycle(&w);
  rec.end();
  std::string got;
  for (auto& p : w.sent) got += text(p);
  TEST_ASSERT_EQUAL_STRING_MESSAGE("Kmila!", got.c_str(), "the run echoed every byte");
  return rec.stream;
}

void test_a_recorded_run_replays_to_the_same_state() {
  const Kbit k = echo("kmila_uart", false);
  Fpga run(k);
  const std::vector<uint8_t> stream = record_uart_echo(run, 4, 24);
  Replayed again(k);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, again.run(stream), again.fpga.describe());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_REPLAY_ENDED, again.report.end, "the recording ends with the run");
  TEST_ASSERT_EQUAL_UINT64_MESSAGE(24, again.report.cycles, "every cycle replayed");
  TEST_ASSERT_EQUAL_UINT64_MESSAGE(24, again.report.recorded, "the run's cycles, as recorded");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(7, again.report.checks, "a check every 4 cycles and one at the end");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(1 + 2 * 24, again.steps, "the power-up and both edges of each cycle, one call each");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE((uint32_t)stream.size(), again.report.used, "the whole stream replayed");
  same_ports(run, again.fpga, "uart echo");
}

void test_inputs_between_edges_replay_with_an_asynchronous_reset() {
  Kbit k;
  uint32_t clk = k.input(1, "clk"), rst = k.input(1, "rst");
  uint32_t q = k.vec(8), d = k.vec(8), one = k.vec(8, {1}), reset_value = k.vec(8, {0x3C});
  k.op(ADD, d, q, one);
  k.reg(k.ports[clk * 4], 0, d, q, RISING | HAS_ARST | ARST_HIGH, k.ports[rst * 4], 0, reset_value);
  uint32_t out = k.port(q, 1, "q");
  Fpga run(k);
  Recorded rec(run, 1024, 0);
  rec.power_up();
  for (int i = 0; i < 5; i++) rec.cycle();
  rec.input(rst, {1});  // between edges: the reset acts at once
  rec.settle();
  rec.cycle();
  rec.input(rst, {0});
  rec.settle();
  for (int i = 0; i < 3; i++) rec.cycle();
  rec.end();
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(0x3F, run.read32(out), "the run: reset to 0x3C, then three counts");
  Replayed again(k);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, again.run(rec.stream), again.fpga.describe());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_REPLAY_ENDED, again.report.end, "ended");
  TEST_ASSERT_EQUAL_UINT64_MESSAGE(9, again.report.cycles, "nine cycles");
  same_ports(run, again.fpga, "counter with reset");
}

void test_a_full_buffer_stops_the_recording_not_the_run() {
  const Kbit k = echo("kmila_udp", true);
  Fpga run(k);
  Recorded rec(run, 0, 0);  // the smallest buffer the recorder takes
  rec.drain = false;        // nobody reads it: it fills
  Wire w;
  w.incoming = {std::vector<uint8_t>(300, 'a'), std::vector<uint8_t>(300, 'b'), std::vector<uint8_t>(300, 'c')};
  rec.power_up();
  for (int i = 0; i < 1000; i++) rec.cycle(&w);
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(3, (uint32_t)w.sent.size(), "the run went on: three packets echoed");
  uint64_t full_at = 0;
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_RECORD_FULL, kvfpga_recorder_state(rec.r, &full_at), "the recorder is full");
  TEST_ASSERT_TRUE_MESSAGE(full_at > 0 && full_at < 1000, "it filled during the run");
  rec.end();  // full: nothing more is written
  Replayed again(k);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, again.run(rec.stream), again.fpga.describe());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_REPLAY_FULL, again.report.end, "the replay says the recording filled");
  TEST_ASSERT_EQUAL_UINT64_MESSAGE(full_at, again.report.recorded, "and at which cycle");
  TEST_ASSERT_TRUE_MESSAGE(again.report.cycles <= full_at, "it replays up to its last record");
}

void test_a_cut_recording_replays_up_to_its_last_whole_record() {
  const Kbit k = echo("kmila_uart", false);
  Fpga run(k);
  std::vector<uint8_t> stream = record_uart_echo(run, 4, 24);
  stream.resize(stream.size() - 3);  // the end record, cut
  Replayed again(k);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, again.run(stream), again.fpga.describe());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_REPLAY_CUT, again.report.end, "a stream without its end is cut");
  TEST_ASSERT_TRUE_MESSAGE(again.report.used < stream.size(), "it stops where the last whole record ends");
  TEST_ASSERT_EQUAL_UINT64_MESSAGE(24, again.report.cycles, "the cycles before the cut, replayed");
}

// The stream of record_uart_echo with the packet received changed to "Knila": the design echoes an 'n' the run never
// sent.
std::vector<uint8_t> knila(std::vector<uint8_t> stream) {
  const uint8_t kmila[] = {'K', 'm', 'i', 'l', 'a'};
  auto at = std::search(stream.begin(), stream.end(), kmila, kmila + 5);
  TEST_ASSERT_TRUE_MESSAGE(at != stream.end(), "the packet received is in the stream");
  at[1] = 'n';
  return stream;
}

void test_a_replay_that_differs_says_what_and_where() {
  const Kbit k = echo("kmila_uart", false);
  {
    // Without checks of the outputs, the packet sent tells it, at the cycle it is sent.
    Fpga run(k);
    Replayed again(k);
    TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_DIVERGED, again.run(knila(record_uart_echo(run, 0, 24))), again.fpga.describe());
    TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_DIVERGED_PACKET, again.fpga.error.op, again.fpga.describe());
    TEST_ASSERT_EQUAL_UINT32_MESSAGE(0, again.fpga.error.index, "block 0");
    TEST_ASSERT_TRUE_MESSAGE(again.report.cycles > 0 && again.report.cycles < 24, "the cycle where it differs");
    TEST_ASSERT_NOT_NULL_MESSAGE(strstr(again.fpga.describe(), "sent a packet with CRC32"), again.fpga.describe());
  }
  uint64_t by_packet = 0;
  {
    Fpga run(k);
    Replayed again(k);
    again.run(knila(record_uart_echo(run, 0, 24)));
    by_packet = again.report.cycles;
  }
  {
    // Checking every cycle, the outputs tell it first: the 'n' reaches tx_data while the refused 'K' waits to be sent.
    Fpga run(k);
    Replayed again(k);
    TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_DIVERGED, again.run(knila(record_uart_echo(run, 1, 24))), again.fpga.describe());
    TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_DIVERGED_OUTPUTS, again.fpga.error.op, again.fpga.describe());
    TEST_ASSERT_TRUE_MESSAGE(again.report.cycles > 0 && again.report.cycles < by_packet, "before the packet is sent");
    TEST_ASSERT_EQUAL_UINT64_MESSAGE(again.report.cycles - 1, again.report.checked, "the last cycle that matched");
  }
  const std::vector<uint8_t> stream = [&] {
    Fpga run(k);
    return record_uart_echo(run, 4, 24);
  }();

  Replayed wrong(k);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_RECORD_KBIT, wrong.run(stream, 0x12345678u), wrong.fpga.describe());
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(wrong.fpga.describe(), "replay it with that .kbit"), wrong.fpga.describe());

  Replayed junk(k);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_RECORD, junk.run(std::vector<uint8_t>{'K', 'B', 'I', 'T'}), junk.fpga.describe());
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(junk.fpga.describe(), "not a Kmila recording"), junk.fpga.describe());
}

// ---- Tri-state outputs and inouts (format 4, D-HW38/D-HW39) ----

// A bus as the compiler writes one: a 4-bit inout `bus` driven with `d` where `oe` is 1, and read back as its pad
// (enable ? data : outside) by `seen` and by a register `q`, which a tri-state output `y` drives out with the same
// enable. Ports: clk 0, oe 1, d 2, bus 3 (inout: its vector is the outside value), seen 4, q 5, y 6 (tri-state).
struct Bus {
  Kbit k;
  uint32_t clk, oe, d, bus, seen, q, y;
  uint32_t outside, pad, rq;
  Bus() {
    k.version = KVFPGA_FORMAT_TRISTATE;
    clk = k.input(1, "clk");
    oe = k.input(4, "oe");
    d = k.input(4, "d");
    outside = k.vec(4);
    bus = k.port(outside, KVFPGA_DIR_INOUT, "bus");
    uint32_t enable = k.ports[oe * 4], data = k.ports[d * 4];
    uint32_t released = k.vec(4), driven = k.vec(4), kept = k.vec(4);
    pad = k.vec(4);
    k.op(NOT, released, enable);
    k.op(AND, driven, data, enable);
    k.op(AND, kept, outside, released);
    k.op(OR, pad, driven, kept);
    seen = k.port(pad, KVFPGA_DIR_OUTPUT, "seen");
    rq = k.vec(4);
    k.reg(k.ports[clk * 4], 0, pad, rq, RISING);
    q = k.port(rq, KVFPGA_DIR_OUTPUT, "q");
    y = k.port(rq, KVFPGA_DIR_TRISTATE, "y");
    k.driver(bus, data, enable);
    k.driver(y, rq, enable);
  }
};

void test_a_port_with_an_enable_gives_its_data_and_enable_and_an_inout_reads_its_pad() {
  Bus t;
  Fpga f(t.k);
  kvfpga_signal_info info;
  TEST_ASSERT_EQUAL_INT32(KVFPGA_OK, kvfpga_port(f.f, t.bus, &info));
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_DIR_INOUT, info.direction, "bus is an inout");
  kvfpga_driver_info driver;
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, kvfpga_driver(f.f, t.bus, &driver), "the inout has a driver");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(t.k.ports[t.d * 4], driver.data, "the inout's data is d's vector");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(t.k.ports[t.oe * 4], driver.enable, "the inout's enable is oe's vector");
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, kvfpga_driver(f.f, t.y, &driver), "the tri-state output has a driver");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(t.rq, driver.data, "a tri-state output's data is its own vector");
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_DIRECTION, kvfpga_driver(f.f, t.seen, &driver), "an output has no enable");
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_PORT, kvfpga_driver(f.f, 99, &driver), "port 99 does not exist");

  f.set(t.oe, {0x3});
  f.set(t.d, {0x5});
  f.set(t.bus, {0xA});  // the outside value: what the pins show where the design lets go
  f.settle();
  // Bits 0-1 driven with d (01), bits 2-3 released, read from outside (10): 1001.
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0x9, f.read32(t.seen), "the pad: enable ? data : outside, bit by bit");
  f.set(t.clk, {1});
  f.settle();
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0x9, f.read32(t.q), "the register takes the pad");
  f.set(t.oe, {0x0});
  f.set(t.bus, {0x6});
  f.settle();
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0x6, f.read32(t.seen), "every bit released: the pad is the outside value");

  int32_t s = kvfpga_set_input(f.f, t.y, nullptr, 0, &f.error);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_E_DIRECTION, s, f.describe());
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(f.describe(), "port 6 is a tri-state output"), f.describe());
}

void test_bad_drivers_are_refused_naming_the_driver_or_port() {
  {
    Bus t;
    t.k.drivers.resize(4);  // y's entry missing
    expect_refused(t.k.image(), KVFPGA_E_DRIVER, "port 6 has an enable (a tri-state output or an inout), and the drivers section has no entry for it",
                   "a tri-state output without its entry");
  }
  {
    Bus t;
    t.k.drivers[5] = t.k.ports[t.d * 4];  // y's data, d's vector
    expect_refused(t.k.image(), KVFPGA_E_DRIVER, "driver 1: a tri-state output's data is its port's vector",
                   "a tri-state output's data elsewhere");
  }
  {
    Bus t;
    t.k.drivers[0] = t.d;  // an input's entry
    expect_refused(t.k.image(), KVFPGA_E_DRIVER, "driver 0 names port 2, which has no enable", "an input's entry");
  }
  {
    Bus t;
    t.k.drivers[4] = t.bus;  // the inout's entry twice
    expect_refused(t.k.image(), KVFPGA_E_DRIVER, "driver 1 names port 3, which has no enable, does not exist or comes before the first one it may name (4)",
                   "an entry repeated");
  }
  {
    Bus t;
    t.k.drivers[2] = t.k.vec(1);  // the inout's enable, 1 bit
    expect_refused(t.k.image(), KVFPGA_E_WIDTH, "driver 0: its enable has width 1; it must be 4", "an enable narrower than its port");
  }
  {
    Bus t;
    t.k.version = KVFPGA_FORMAT_BLOCKS;  // format 2 does not know direction 6
    expect_refused(t.k.image(), KVFPGA_E_OPERAND, "port 3: its direction is number 6, but there are 5", "an inout in format 2");
  }
  {
    Bus t;
    t.k.version = KVFPGA_FORMAT_VERSION;
    expect_refused(t.k.image(), KVFPGA_E_OPERAND, "port 3: its direction is number 6, but there are 2", "an inout in format 1");
  }
  char text[300];
  kvfpga_error old = {KVFPGA_E_VERSION, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, 0, KVFPGA_FORMAT_BLOCKS, KVFPGA_FORMAT_TRISTATE};
  kvfpga_describe(&old, text, sizeof text);  // a core of format 2 that met a format 4: what a firmware before 0.8.0 says
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(text, "a tri-state output or an inout port"), text);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(text, "flash this Kmila's firmware"), text);
}

void test_an_inouts_outside_value_is_recorded_and_replays_to_the_same_state() {
  Bus t;
  Fpga run(t.k);
  Recorded rec(run, 2048, 1);
  rec.input(t.oe, {0xF});
  rec.input(t.d, {0x3});
  rec.power_up();
  rec.cycle();
  rec.input(t.oe, {0x0});  // released: the bus reads what is outside
  rec.input(t.bus, {0xC});
  rec.settle();
  rec.cycle();
  rec.input(t.bus, {0x5});
  rec.settle();
  rec.cycle();
  rec.end();
  TEST_ASSERT_EQUAL_HEX32_MESSAGE(0x5, run.read32(t.q), "the run: the register took the outside value");
  Replayed again(t.k);
  TEST_ASSERT_EQUAL_INT32_MESSAGE(KVFPGA_OK, again.run(rec.stream), again.fpga.describe());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(KVFPGA_REPLAY_ENDED, again.report.end, "ended");
  TEST_ASSERT_EQUAL_UINT64_MESSAGE(3, again.report.cycles, "three cycles");
  same_ports(run, again.fpga, "bus with an inout");
}

}  // namespace

void setUp() {}
void tearDown() {}

int main(int, char**) {
  UNITY_BEGIN();
  RUN_TEST(test_crc32_is_zlibs);
  RUN_TEST(test_arithmetic_wraps_at_its_width_also_across_words);
  RUN_TEST(test_division_truncates_or_floors_and_by_zero_is_zero);
  RUN_TEST(test_comparisons_and_reductions_give_one_bit);
  RUN_TEST(test_shifts_fill_and_saturate);
  RUN_TEST(test_select_reads_a_slice_and_zero_outside);
  RUN_TEST(test_copy_ext_and_mux_move_bits);
  RUN_TEST(test_flip_flops_sample_together_on_their_edge);
  RUN_TEST(test_power_up_inputs_are_not_edges);
  RUN_TEST(test_asynchronous_reset_wins_over_the_clock);
  RUN_TEST(test_latch_follows_while_enabled_and_holds_after);
  RUN_TEST(test_ripple_clocks_settle_in_one_call);
  RUN_TEST(test_a_latch_feeding_itself_inverted_is_an_oscillation);
  RUN_TEST(test_memory_writes_on_the_edge_by_enable_mask_and_reads_at_once);
  RUN_TEST(test_damaged_or_foreign_images_are_refused_with_their_cause);
  RUN_TEST(test_bad_elements_are_refused_naming_the_element_and_field);
  RUN_TEST(test_arena_and_ports_are_checked_at_use);
  RUN_TEST(test_a_blocks_ports_are_written_and_read_by_the_host);
  RUN_TEST(test_bad_blocks_are_refused_naming_the_block_or_port);
  RUN_TEST(test_a_format_the_firmware_does_not_run_says_what_to_do);
  RUN_TEST(test_a_uart_echo_sends_back_each_byte_in_order);
  RUN_TEST(test_a_blocks_output_changes_with_the_edge_like_a_register);
  RUN_TEST(test_a_busy_transport_holds_tx_ready_low_and_loses_nothing);
  RUN_TEST(test_packets_keep_their_bounds_with_last);
  RUN_TEST(test_a_block_the_core_does_not_know_is_refused_naming_it);
  RUN_TEST(test_crc32_update_continues_a_crc);
  RUN_TEST(test_a_recorded_run_replays_to_the_same_state);
  RUN_TEST(test_inputs_between_edges_replay_with_an_asynchronous_reset);
  RUN_TEST(test_a_full_buffer_stops_the_recording_not_the_run);
  RUN_TEST(test_a_cut_recording_replays_up_to_its_last_whole_record);
  RUN_TEST(test_a_replay_that_differs_says_what_and_where);
  RUN_TEST(test_a_port_with_an_enable_gives_its_data_and_enable_and_an_inout_reads_its_pad);
  RUN_TEST(test_bad_drivers_are_refused_naming_the_driver_or_port);
  RUN_TEST(test_an_inouts_outside_value_is_recorded_and_replays_to_the_same_state);
  return UNITY_END();
}
