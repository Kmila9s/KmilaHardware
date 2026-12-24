// Recording a run and replaying it the same (kvfpga_record.h, docs/GRABACION.md): the recorder and the replay, once
// for the board and the PC. No dynamic memory, no exceptions; C++11 like the core.
#include "kvfpga_record.h"

#include <string.h>

namespace {

// ---- The stream (docs/GRABACION.md «Registros») ----
// Each record: its type, then its fields; numbers as LEB128 varints, words and CRCs as 4 bytes little-endian.
enum Tag : uint8_t {
  kBegin = 1,    // "KREC", version, kbit_crc, clock_port + 1 (0: none), check_every, host_length, host
  kInput = 2,    // port, word_count, words
  kPowerUp = 3,  //
  kRises = 4,    // n: n steps from a rising edge, alternating (rise, fall, rise...)
  kFalls = 5,    // n: n steps from a falling edge
  kSettle = 6,   //
  kSend = 7,     // block, flags (1: taken, 2: a new packet; then length and CRC32 of dest and data)
  kReceive = 8,  // block, length, flags (1: a source; then its 6 bytes), data
  kStatus = 9,   // block, value
  kCheck = 10,   // cycles, CRC32 of the outputs
  kFull = 11,    // cycles
  kEnd = 12,     // cycles
};
const uint8_t kMagic[4] = {'K', 'R', 'E', 'C'};
// Room kept for the record that says the buffer filled.
const uint32_t kReserve = 16;
// The longest record but the data it carries: a type, varints and a CRC.
const uint32_t kHead = 48;

uint32_t align8(uint32_t n) { return (n + 7u) & ~7u; }

// The buffer holds at least the first record, the longest packet and the end.
uint32_t buffer_size(uint32_t asked) {
  const uint32_t least = 2 * kHead + KVFPGA_BLOCK_MAX_PACKET + kReserve;
  return align8(asked < least ? least : asked);
}

void put_le(uint8_t* to, uint32_t v) {
  for (int i = 0; i < 4; i++) to[i] = (uint8_t)(v >> (8 * i));
}

// A record built before it goes to the ring, so a record is written whole or not at all.
struct Builder {
  uint8_t bytes[kHead];
  uint32_t n = 0;
  Builder() {}  // nothing: write() then writes only the steps waiting
  explicit Builder(uint8_t tag) { bytes[n++] = tag; }
  Builder& var(uint64_t v) {
    do {
      uint8_t b = (uint8_t)(v & 0x7Fu);
      v >>= 7;
      bytes[n++] = (uint8_t)(b | (v ? 0x80u : 0u));
    } while (v);
    return *this;
  }
  Builder& u32(uint32_t v) {
    put_le(bytes + n, v);
    n += 4;
    return *this;
  }
  Builder& raw(const uint8_t* p, uint32_t len) {
    memcpy(bytes + n, p, len);
    n += len;
    return *this;
  }
};

// The ports whose changes both sides fold into the CRC: the design's outputs, what it drives into blocks, and the data
// and the enable of a port with one (format 4: two entries of the same port).
struct Watch {
  uint32_t count;
  uint32_t* port;     // its index
  uint32_t* vector;
  uint32_t* words;    // words of each
  uint32_t* last;     // the words of all, one after another
  uint32_t* scratch;  // as many as the widest
  uint32_t crc;
};

// An input the recording carries (kInput): an input port, or an inout's outside value. A block's ports are not: its
// transport's answers are recorded instead.
bool recorded_input(uint32_t direction) { return direction == KVFPGA_DIR_INPUT || direction == KVFPGA_DIR_INOUT; }

// The vectors of port `i` the CRC covers, in `vectors` (at most 2): an output's or what it drives into a block, its
// own; a tri-state output's or an inout's, its data and its enable. Returns how many.
uint32_t watched(const kvfpga* f, uint32_t i, const kvfpga_signal_info& s, uint32_t vectors[2]) {
  kvfpga_driver_info d;
  if (s.direction == KVFPGA_DIR_OUTPUT || s.direction == KVFPGA_DIR_TO_BLOCK) {
    vectors[0] = s.vector;
    return 1;
  }
  if (kvfpga_driver(f, i, &d) != KVFPGA_OK) return 0;
  vectors[0] = d.data;
  vectors[1] = d.enable;
  return 2;
}

// Words of the widest input the recording carries: the replay's room to set one.
uint32_t input_words(const kvfpga* f) {
  uint32_t widest = 0;
  for (uint32_t i = 0; i < kvfpga_port_count(f); i++) {
    kvfpga_signal_info s;
    if (kvfpga_port(f, i, &s) == KVFPGA_OK && recorded_input(s.direction) && (s.width + 31) / 32 > widest)
      widest = (s.width + 31) / 32;
  }
  return widest;
}

uint32_t watch_bytes(const kvfpga* f) {
  uint32_t entries = 0, words = 0, widest = 0;
  for (uint32_t i = 0; i < kvfpga_port_count(f); i++) {
    kvfpga_signal_info s;
    uint32_t vectors[2];
    if (kvfpga_port(f, i, &s) != KVFPGA_OK) continue;
    const uint32_t n = watched(f, i, s, vectors), w = (s.width + 31) / 32;  // data and enable have the port's width
    entries += n;
    words += n * w;
    if (n && w > widest) widest = w;
  }
  return align8(3 * entries * 4) + align8((words + widest) * 4);
}

// Lays the watch in `at` (watch_bytes long) with the design's values now.
void watch_open(Watch& w, const kvfpga* f, uint8_t* at) {
  w.count = 0;
  for (uint32_t i = 0; i < kvfpga_port_count(f); i++) {
    kvfpga_signal_info s;
    uint32_t vectors[2];
    if (kvfpga_port(f, i, &s) == KVFPGA_OK) w.count += watched(f, i, s, vectors);
  }
  w.port = reinterpret_cast<uint32_t*>(at);
  w.vector = w.port + w.count;
  w.words = w.vector + w.count;
  w.last = reinterpret_cast<uint32_t*>(at + align8(3 * w.count * 4));
  uint32_t k = 0, total = 0;
  for (uint32_t i = 0; i < kvfpga_port_count(f); i++) {
    kvfpga_signal_info s;
    uint32_t vectors[2];
    if (kvfpga_port(f, i, &s) != KVFPGA_OK) continue;
    for (uint32_t j = 0, n = watched(f, i, s, vectors); j < n; j++) {
      w.port[k] = i;
      w.vector[k] = vectors[j];
      w.words[k] = (s.width + 31) / 32;
      kvfpga_read(f, vectors[j], w.last + total, w.words[k]);
      total += w.words[k];
      k++;
    }
  }
  w.scratch = w.last + total;
  w.crc = 0;
}

// Words as the stream and the CRCs carry them, little-endian: in place on a little-endian host (the ESP32 and the PCs),
// a word at a time elsewhere.
#if defined(__BYTE_ORDER__) && __BYTE_ORDER__ == __ORDER_LITTLE_ENDIAN__
const bool kLittleEndian = true;
#else
const bool kLittleEndian = false;
#endif

uint32_t crc_words(uint32_t crc, const uint32_t* words, uint32_t n) {
  if (kLittleEndian) return kvfpga_crc32_update(crc, reinterpret_cast<const uint8_t*>(words), n * 4);
  for (uint32_t i = 0; i < n; i++) {
    uint8_t b[4];
    put_le(b, words[i]);
    crc = kvfpga_crc32_update(crc, b, 4);
  }
  return crc;
}

// After a step: each watched port that changed, with the cycle and the step, into the CRC.
void watch_fold(Watch& w, const kvfpga* f, uint64_t cycles, uint32_t step) {
  uint32_t* last = w.last;
  for (uint32_t k = 0; k < w.count; k++) {
    const uint32_t n = w.words[k];
    kvfpga_read(f, w.vector[k], w.scratch, n);
    if (memcmp(w.scratch, last, n * 4) != 0) {
      memcpy(last, w.scratch, n * 4);
      uint8_t head[13];
      put_le(head, (uint32_t)cycles);
      put_le(head + 4, (uint32_t)(cycles >> 32));
      head[8] = (uint8_t)step;
      put_le(head + 9, w.port[k]);
      w.crc = crc_words(kvfpga_crc32_update(w.crc, head, sizeof head), last, n);
    }
    last += n;
  }
}

// A packet as both sides compare it: its destination (ESP-NOW) and its bytes.
uint32_t packet_crc(const uint8_t* data, uint32_t length, const uint8_t* dest) {
  return kvfpga_crc32_update(dest ? kvfpga_crc32(dest, 6) : 0, data, length);
}

int32_t fail(kvfpga_error* e, int32_t code, uint32_t kind, uint32_t index, uint32_t field, uint32_t op, uint32_t expected,
             uint32_t got) {
  if (e) *e = {code, kind, index, field, op, expected, got};
  return code;
}

}  // namespace

// ---- The recorder ----

struct kvfpga_recorder {
  const kvfpga* f;
  kvfpga_block_io io;     // what kvfpga_recorder_io gives: these functions, with the recorder as user
  kvfpga_block_io inner;  // the host's
  uint8_t* ring;
  uint32_t size, head, used;  // first byte held and bytes held (sent to the reader or not)
  uint64_t released;          // bytes of the stream the reader confirmed (kvfpga_recorder_read's `from`)
  uint32_t blocks;
  uint32_t* status;  // the last status answered, per block
  uint8_t* busy;     // the last send of the block was refused: the next one offers the same packet
  Watch watch;
  uint64_t cycles, last_check;
  uint32_t check_every;
  uint32_t state;
  uint32_t last_step;  // the step settled last (KVFPGA_STEP_*), folded into the CRC with its changes
  uint8_t run_tag;  // kRises or kFalls when steps wait to be written, else 0
  uint8_t run_next; // the step that continues them
  uint64_t run_count;
};

namespace {

void ring_put(kvfpga_recorder* r, const uint8_t* p, uint32_t n) {
  uint32_t at = (r->head + r->used) % r->size;
  while (n) {
    uint32_t chunk = r->size - at < n ? r->size - at : n;
    memcpy(r->ring + at, p, chunk);
    p += chunk;
    n -= chunk;
    r->used += chunk;
    at = 0;
  }
}

// The steps waiting, as one record.
Builder pending(const kvfpga_recorder* r) {
  if (!r->run_tag) return Builder();
  Builder b(r->run_tag);
  b.var(r->run_count);
  return b;
}

// Writes the steps waiting and then `data` (the record's head) and `payload` (its data, after the head), whole or, when
// the buffer has no room for them and the end, not at all: then the recorder is full.
bool write(kvfpga_recorder* r, const Builder& rec, const uint8_t* payload, uint32_t payload_len,
           const uint32_t* words = nullptr, uint32_t word_count = 0) {
  if (r->state != KVFPGA_RECORDING) return false;
  const Builder steps = pending(r);
  const uint32_t need = steps.n + rec.n + payload_len + 4 * word_count;
  if (r->size - r->used < need + kReserve) {
    // Full: the steps waiting are not written, so the recording holds whole the cycles before their rises; that is
    // the cycle it says (and the one kvfpga_recorder_state gives from now on).
    const uint64_t lost = r->run_tag == kRises ? (r->run_count + 1) / 2 : r->run_tag == kFalls ? r->run_count / 2 : 0;
    r->cycles -= lost;
    Builder full(kFull);
    full.var(r->cycles);
    ring_put(r, full.bytes, full.n);
    r->state = KVFPGA_RECORD_FULL;
    return false;
  }
  if (steps.n) ring_put(r, steps.bytes, steps.n);
  r->run_tag = 0;
  ring_put(r, rec.bytes, rec.n);
  if (payload_len) ring_put(r, payload, payload_len);
  if (kLittleEndian) {
    ring_put(r, reinterpret_cast<const uint8_t*>(words), 4 * word_count);
  } else {
    for (uint32_t i = 0; i < word_count; i++) {
      uint8_t b[4];
      put_le(b, words[i]);
      ring_put(r, b, 4);
    }
  }
  return true;
}

uint32_t rec_send(void* user, uint32_t block, const uint8_t* data, uint32_t length, const uint8_t* dest) {
  kvfpga_recorder* r = static_cast<kvfpga_recorder*>(user);
  const uint32_t taken = r->inner.send ? r->inner.send(r->inner.user, block, data, length, dest) : 1u;
  if (block < r->blocks) {
    const bool fresh = !r->busy[block];
    Builder b(kSend);
    b.var(block).var((taken ? 1u : 0u) | (fresh ? 2u : 0u));
    if (fresh) b.var(length).u32(packet_crc(data, length, dest));
    write(r, b, nullptr, 0);
    r->busy[block] = taken ? 0 : 1;
  }
  return taken;
}

uint32_t rec_receive(void* user, uint32_t block, uint8_t* data, uint32_t capacity, uint8_t* src) {
  kvfpga_recorder* r = static_cast<kvfpga_recorder*>(user);
  uint32_t n = r->inner.receive ? r->inner.receive(r->inner.user, block, data, capacity, src) : 0u;
  if (n > capacity) n = capacity;  // as the blocks take it
  if (n && block < r->blocks) {
    static const uint8_t kNoSource[6] = {0, 0, 0, 0, 0, 0};
    const bool source = memcmp(src, kNoSource, 6) != 0;
    Builder b(kReceive);
    b.var(block).var(n).var(source ? 1u : 0u);
    if (source) b.raw(src, 6);
    write(r, b, data, n);
  }
  return n;
}

uint32_t rec_status(void* user, uint32_t block) {
  kvfpga_recorder* r = static_cast<kvfpga_recorder*>(user);
  const uint32_t v = r->inner.status ? r->inner.status(r->inner.user, block) : 0u;
  if (block < r->blocks && v != r->status[block]) {
    Builder b(kStatus);
    b.var(block).var(v);
    write(r, b, nullptr, 0);
    r->status[block] = v;
  }
  return v;
}

void rec_pwm(void* user, uint32_t block, uint32_t duty, uint32_t enable) {
  kvfpga_recorder* r = static_cast<kvfpga_recorder*>(user);
  if (r->inner.pwm) r->inner.pwm(r->inner.user, block, duty, enable);
}

void check(kvfpga_recorder* r) {
  Builder b(kCheck);
  b.var(r->cycles).u32(r->watch.crc);
  if (write(r, b, nullptr, 0)) r->last_check = r->cycles;
}

}  // namespace

extern "C" {

uint32_t kvfpga_recorder_measure(const kvfpga* f, uint32_t buffer_bytes) {
  const uint32_t blocks = kvfpga_block_count(f);
  return align8(sizeof(kvfpga_recorder)) + buffer_size(buffer_bytes) + align8(blocks * 4) + align8(blocks) + watch_bytes(f);
}

kvfpga_recorder* kvfpga_recorder_open(const kvfpga* f, void* arena, uint32_t arena_bytes, uint32_t buffer_bytes,
                                      const kvfpga_record_info* info, kvfpga_error* error) {
  if (((uintptr_t)arena & 7u) != 0) {
    fail(error, KVFPGA_E_ALIGN, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, 0, 8, (uint32_t)((uintptr_t)arena & 7u));
    return nullptr;
  }
  const uint32_t buffer = buffer_size(buffer_bytes);
  const uint32_t need = kvfpga_recorder_measure(f, buffer_bytes);
  if (arena_bytes < need) {
    fail(error, KVFPGA_E_ARENA, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, 0, need, arena_bytes);
    return nullptr;
  }
  uint8_t* at = static_cast<uint8_t*>(arena);
  kvfpga_recorder* r = reinterpret_cast<kvfpga_recorder*>(at);
  at += align8(sizeof(kvfpga_recorder));
  memset(r, 0, sizeof *r);
  r->f = f;
  r->ring = at;
  r->size = buffer;
  at += buffer;
  r->blocks = kvfpga_block_count(f);
  r->status = reinterpret_cast<uint32_t*>(at);
  at += align8(r->blocks * 4);
  r->busy = at;
  at += align8(r->blocks);
  memset(r->status, 0, r->blocks * 4);
  memset(r->busy, 0, r->blocks);
  watch_open(r->watch, f, at);
  r->check_every = info->check_every;
  r->state = KVFPGA_RECORDING;
  r->io = {r, &rec_send, &rec_receive, &rec_status, &rec_pwm};
  const uint32_t host = info->host_length < sizeof info->host ? info->host_length : (uint32_t)sizeof info->host;
  Builder b(kBegin);
  b.raw(kMagic, 4).var(KVFPGA_RECORD_VERSION).u32(info->kbit_crc);
  b.var(info->clock_port == KVFPGA_NO_CLOCK ? 0u : (uint64_t)info->clock_port + 1).var(info->check_every).var(host);
  write(r, b, info->host, host);
  return r;
}

void kvfpga_recorder_input(kvfpga_recorder* r, uint32_t port, const uint32_t* words, uint32_t word_count) {
  Builder b(kInput);
  b.var(port).var(word_count);
  write(r, b, nullptr, 0, words, word_count);
}

void kvfpga_recorder_step(kvfpga_recorder* r, uint32_t step) {
  if (r->state != KVFPGA_RECORDING) return;
  r->last_step = step;
  if (step == KVFPGA_STEP_RISE || step == KVFPGA_STEP_FALL) {
    if (r->run_tag && r->run_next == step) {
      r->run_count++;
    } else {
      // A run that does not alternate (two rises in a row): the steps so far are written, a new run begins. (Before
      // this rise is counted: if the buffer fills here, the recording holds the cycles before it.)
      if (r->run_tag && !write(r, Builder(), nullptr, 0)) return;
      r->run_tag = step == KVFPGA_STEP_RISE ? kRises : kFalls;
      r->run_count = 1;
    }
    if (step == KVFPGA_STEP_RISE) r->cycles++;
    r->run_next = step == KVFPGA_STEP_RISE ? KVFPGA_STEP_FALL : KVFPGA_STEP_RISE;
    return;
  }
  write(r, Builder(step == KVFPGA_STEP_POWER_UP ? kPowerUp : kSettle), nullptr, 0);
}

void kvfpga_recorder_settled(kvfpga_recorder* r) {
  if (r->state != KVFPGA_RECORDING) return;
  watch_fold(r->watch, r->f, r->cycles, r->last_step);
  if (r->check_every && r->cycles >= r->last_check + r->check_every) check(r);
}

const kvfpga_block_io* kvfpga_recorder_io(kvfpga_recorder* r, const kvfpga_block_io* inner) {
  if (inner)
    r->inner = *inner;
  else
    memset(&r->inner, 0, sizeof r->inner);
  return &r->io;
}

void kvfpga_recorder_end(kvfpga_recorder* r) {
  if (r->state != KVFPGA_RECORDING) return;
  check(r);
  Builder b(kEnd);
  b.var(r->cycles);
  if (write(r, b, nullptr, 0)) r->state = KVFPGA_RECORD_ENDED;
}

int32_t kvfpga_recorder_read(kvfpga_recorder* r, uint64_t from, uint8_t* out, uint32_t capacity, uint32_t* length,
                             kvfpga_error* error) {
  *length = 0;
  const uint64_t end = r->released + r->used;
  if (from < r->released || from > end)
    return fail(error, KVFPGA_E_RECORD_READ, KVFPGA_KIND_NONE, (uint32_t)end, KVFPGA_FIELD_NONE, 0, (uint32_t)r->released,
                (uint32_t)from);
  const uint32_t drop = (uint32_t)(from - r->released);  // received by the reader: their room is free again
  r->head = (r->head + drop) % r->size;
  r->used -= drop;
  r->released = from;
  const uint32_t n = r->used < capacity ? r->used : capacity;
  const uint32_t first = r->size - r->head < n ? r->size - r->head : n;
  memcpy(out, r->ring + r->head, first);
  memcpy(out + first, r->ring, n - first);
  *length = n;
  return KVFPGA_OK;
}

uint32_t kvfpga_recorder_pending(const kvfpga_recorder* r) { return r->used; }

uint32_t kvfpga_recorder_state(const kvfpga_recorder* r, uint64_t* cycles) {
  if (cycles) *cycles = r->cycles;
  return r->state;
}

}  // extern "C"

// ---- The replay ----

namespace {

struct Reader {
  const uint8_t* p;
  uint32_t length, at;
  bool cut;  // the stream ended inside a record
  uint64_t var() {
    uint64_t v = 0;
    for (int shift = 0; shift < 64; shift += 7) {
      if (at >= length) return cut = true, 0;
      const uint8_t b = p[at++];
      v |= (uint64_t)(b & 0x7Fu) << shift;
      if (!(b & 0x80u)) return v;
    }
    return v;
  }
  uint32_t u32() {
    if (length - at < 4 || at > length) return cut = true, 0;
    uint32_t v = 0;
    for (int i = 0; i < 4; i++) v |= (uint32_t)p[at++] << (8 * i);
    return v;
  }
  const uint8_t* bytes(uint32_t n) {
    if (at > length || length - at < n) return cut = true, nullptr;
    const uint8_t* q = p + at;
    at += n;
    return q;
  }
};

// An answer of the transport as the recording has it.
struct Answer {
  uint8_t tag;  // kSend, kReceive or kStatus; 0 when the next record is none of them
  uint32_t block, flags, length, crc;
  const uint8_t* src;
  const uint8_t* data;
  uint32_t end;  // where the record ends
};

struct Replay {
  kvfpga* f;
  kvfpga_blocks* blocks;
  uint32_t block_count;
  uint32_t* status;
  uint8_t* busy;
  uint32_t* input;  // an input port's words, aligned
  uint32_t input_words;
  Watch watch;
  Reader in;
  bool answers;  // the step running is the last of its run: the records after it answer its transport
  kvfpga_error diverged;
  kvfpga_block_io io;
};

// The record at the reader, if it is an answer (it is not consumed).
Answer peek(const Replay& r) {
  Answer a = {};
  Reader q = r.in;
  if (q.at >= q.length) return a;
  const uint8_t tag = q.p[q.at++];
  if (tag != kSend && tag != kReceive && tag != kStatus) return a;
  a.block = (uint32_t)q.var();
  if (tag == kSend) {
    a.flags = (uint32_t)q.var();
    if (a.flags & 2u) {
      a.length = (uint32_t)q.var();
      a.crc = q.u32();
    }
  } else if (tag == kReceive) {
    a.length = (uint32_t)q.var();
    a.flags = (uint32_t)q.var();
    if (a.flags & 1u) a.src = q.bytes(6);
    a.data = q.bytes(a.length);
  } else {
    a.flags = (uint32_t)q.var();
  }
  if (q.cut) return Answer{};
  a.tag = tag;
  a.end = q.at;
  return a;
}

void diverge(Replay* r, uint32_t what, uint32_t block, uint32_t expected, uint32_t got) {
  if (r->diverged.code == KVFPGA_OK) r->diverged = {KVFPGA_E_DIVERGED, KVFPGA_KIND_BLOCK, block, KVFPGA_FIELD_NONE, what, expected, got};
}

uint32_t play_send(void* user, uint32_t block, const uint8_t* data, uint32_t length, const uint8_t* dest) {
  Replay* r = static_cast<Replay*>(user);
  const bool fresh = block < r->block_count && !r->busy[block];
  const uint32_t crc = packet_crc(data, length, dest);
  const Answer a = r->answers ? peek(*r) : Answer{};
  if (a.tag != kSend || a.block != block) {
    diverge(r, KVFPGA_DIVERGED_SEND, block, 0, crc);
    return 1;
  }
  r->in.at = a.end;
  if (((a.flags & 2u) != 0) != fresh) diverge(r, KVFPGA_DIVERGED_RETRY, block, (a.flags & 2u) ? 0u : 1u, fresh ? 0u : 1u);
  else if (fresh && (a.crc != crc || a.length != length)) diverge(r, KVFPGA_DIVERGED_PACKET, block, a.crc, crc);
  const uint32_t taken = a.flags & 1u;
  if (block < r->block_count) r->busy[block] = taken ? 0 : 1;
  return taken;
}

uint32_t play_receive(void* user, uint32_t block, uint8_t* data, uint32_t capacity, uint8_t* src) {
  Replay* r = static_cast<Replay*>(user);
  const Answer a = r->answers ? peek(*r) : Answer{};
  if (a.tag != kReceive || a.block != block) return 0;
  r->in.at = a.end;
  if (a.length > capacity) {
    diverge(r, KVFPGA_DIVERGED_RECEIVE, block, capacity, a.length);
    return 0;
  }
  memcpy(data, a.data, a.length);
  if (a.src) memcpy(src, a.src, 6);
  return a.length;
}

uint32_t play_status(void* user, uint32_t block) {
  Replay* r = static_cast<Replay*>(user);
  const Answer a = r->answers ? peek(*r) : Answer{};
  if (a.tag == kStatus && a.block == block && block < r->block_count) {
    r->in.at = a.end;
    r->status[block] = a.flags;
  }
  return block < r->block_count ? r->status[block] : 0;
}

int32_t step(Replay* r, uint32_t clock, uint32_t kind, kvfpga_error* e) {
  if (kind == KVFPGA_STEP_POWER_UP) return kvfpga_power_up(r->f, e);
  if (kind == KVFPGA_STEP_SETTLE) return kvfpga_settle(r->f, e);
  if (kind == KVFPGA_STEP_RISE && r->blocks) return kvfpga_blocks_edge(r->blocks, clock, &r->io, e);
  const uint32_t level = kind == KVFPGA_STEP_RISE ? 1u : 0u;
  if (int32_t s = kvfpga_set_input(r->f, clock, &level, 1, e)) return s;
  return kvfpga_settle(r->f, e);
}

// The first record (kBegin) at the reader into `info`: KVFPGA_OK, or why the stream is not a recording this core reads.
int32_t read_begin(Reader& in, kvfpga_record_info& info, kvfpga_error* error) {
  memset(&info, 0, sizeof info);
  const uint8_t* magic = (in.length > 0 && in.p[0] == kBegin) ? (in.at = 1, in.bytes(4)) : nullptr;
  if (!magic || memcmp(magic, kMagic, 4) != 0)
    return fail(error, KVFPGA_E_RECORD, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, 0, in.length, 0);
  const uint64_t version = in.var();
  if (!in.cut && version != KVFPGA_RECORD_VERSION)
    return fail(error, KVFPGA_E_RECORD_VERSION, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, 0, KVFPGA_RECORD_VERSION, (uint32_t)version);
  info.kbit_crc = in.u32();
  const uint64_t clock = in.var();
  info.clock_port = clock ? (uint32_t)(clock - 1) : KVFPGA_NO_CLOCK;
  info.check_every = (uint32_t)in.var();
  info.host_length = (uint32_t)in.var();
  const uint8_t* host = info.host_length <= sizeof info.host ? in.bytes(info.host_length) : nullptr;
  if (in.cut || !host) return fail(error, KVFPGA_E_RECORD, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, kBegin, in.length, in.at);
  memcpy(info.host, host, info.host_length);
  return KVFPGA_OK;
}

}  // namespace

extern "C" {

int32_t kvfpga_record_info_of(const uint8_t* stream, uint32_t length, kvfpga_record_info* info, kvfpga_error* error) {
  Reader in = {stream, length, 0, false};
  kvfpga_record_info got;
  const int32_t s = read_begin(in, got, error);
  if (s == KVFPGA_OK && info) *info = got;
  return s;
}

uint32_t kvfpga_replay_measure(const kvfpga* f) {
  const uint32_t blocks = kvfpga_block_count(f);
  return align8(sizeof(Replay)) + align8(kvfpga_blocks_measure(f)) + align8(blocks * 4) + align8(blocks) +
         align8(input_words(f) * 4) + watch_bytes(f);
}

int32_t kvfpga_replay(kvfpga* f, void* arena, uint32_t arena_bytes, uint32_t kbit_crc, const uint8_t* stream,
                      uint32_t length, kvfpga_replay_step_fn on_step, void* user, kvfpga_replay_report* report,
                      kvfpga_error* error) {
  kvfpga_replay_report rep;
  memset(&rep, 0, sizeof rep);
  if (report) *report = rep;
  if (((uintptr_t)arena & 7u) != 0)
    return fail(error, KVFPGA_E_ALIGN, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, 0, 8, (uint32_t)((uintptr_t)arena & 7u));
  const uint32_t need = kvfpga_replay_measure(f);
  if (arena_bytes < need) return fail(error, KVFPGA_E_ARENA, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, 0, need, arena_bytes);
  uint8_t* at = static_cast<uint8_t*>(arena);
  Replay* r = reinterpret_cast<Replay*>(at);
  at += align8(sizeof(Replay));
  memset(r, 0, sizeof *r);
  void* block_arena = at;
  at += align8(kvfpga_blocks_measure(f));
  r->f = f;
  r->block_count = kvfpga_block_count(f);
  r->status = reinterpret_cast<uint32_t*>(at);
  at += align8(r->block_count * 4);
  r->busy = at;
  at += align8(r->block_count);
  memset(r->status, 0, r->block_count * 4);
  memset(r->busy, 0, r->block_count);
  r->input = reinterpret_cast<uint32_t*>(at);
  r->input_words = input_words(f);
  at += align8(r->input_words * 4);
  r->in = {stream, length, 0, false};
  r->io = {r, &play_send, &play_receive, &play_status, nullptr};

  // The first record: what the recording was made with.
  Reader& in = r->in;
  kvfpga_record_info& info = rep.info;
  if (int32_t s = read_begin(in, info, error)) return s;
  if (report) report->info = info;
  if (info.kbit_crc != kbit_crc)
    return fail(error, KVFPGA_E_RECORD_KBIT, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, 0, info.kbit_crc, kbit_crc);

  // The design from its power-up, as the recording host started it.
  if (int32_t s = kvfpga_reset(f, error)) return s;
  if (r->block_count) {
    r->blocks = kvfpga_blocks_open(f, block_arena, kvfpga_blocks_measure(f), error);
    if (!r->blocks) return error ? error->code : (int32_t)KVFPGA_E_BLOCK_TYPE;
  }
  if (info.clock_port != KVFPGA_NO_CLOCK) {
    const uint32_t low = 0;
    if (int32_t s = kvfpga_set_input(f, info.clock_port, &low, 1, error)) return s;
  }
  watch_open(r->watch, f, at);

  int32_t status = KVFPGA_OK;
  rep.used = in.at;
  auto finish = [&](int32_t s) {
    if (report) *report = rep;
    return s;
  };
  // One step of the design, folded into the CRC as the recorder did; the answers after it must all be taken.
  auto run = [&](uint32_t kind, bool last) -> int32_t {
    if (kind == KVFPGA_STEP_RISE) rep.cycles++;
    r->answers = last;
    if (int32_t s = step(r, info.clock_port, kind, error)) return s;
    r->answers = false;
    watch_fold(r->watch, f, rep.cycles, kind);
    if (on_step) on_step(user, rep.cycles, kind);
    if (r->diverged.code != KVFPGA_OK) {
      if (error) *error = r->diverged;
      return KVFPGA_E_DIVERGED;
    }
    if (last) {
      const Answer a = peek(*r);
      if (a.tag) return fail(error, KVFPGA_E_DIVERGED, KVFPGA_KIND_BLOCK, a.block, KVFPGA_FIELD_NONE, KVFPGA_DIVERGED_UNASKED, a.tag, 0);
    }
    return KVFPGA_OK;
  };
  while (in.at < length) {
    const uint32_t start = in.at;
    const uint8_t tag = stream[in.at++];
    switch (tag) {
      case kInput: {
        const uint32_t port = (uint32_t)in.var(), count = (uint32_t)in.var();
        if (count > (length - in.at) / 4) in.cut = true;
        if (in.cut) break;
        kvfpga_signal_info s;
        if (kvfpga_port(f, port, &s) != KVFPGA_OK || !recorded_input(s.direction) || count > r->input_words)
          return finish(fail(error, KVFPGA_E_RECORD, KVFPGA_KIND_PORT, port, KVFPGA_FIELD_PORT, tag, length, start));
        for (uint32_t i = 0; i < count; i++) r->input[i] = in.u32();
        if ((status = kvfpga_set_input(f, port, r->input, count, error)) != KVFPGA_OK) return finish(status);
        break;
      }
      case kPowerUp:
      case kSettle:
        if ((status = run(tag == kPowerUp ? KVFPGA_STEP_POWER_UP : KVFPGA_STEP_SETTLE, true)) != KVFPGA_OK) return finish(status);
        break;
      case kRises:
      case kFalls: {
        const uint64_t n = in.var();
        if (in.cut) break;
        uint32_t kind = tag == kRises ? KVFPGA_STEP_RISE : KVFPGA_STEP_FALL;
        for (uint64_t i = 0; i < n; i++) {
          if ((status = run(kind, i + 1 == n)) != KVFPGA_OK) return finish(status);
          kind = kind == KVFPGA_STEP_RISE ? KVFPGA_STEP_FALL : KVFPGA_STEP_RISE;
        }
        break;
      }
      case kCheck: {
        const uint64_t cycles = in.var();
        const uint32_t crc = in.u32();
        if (in.cut) break;
        if (cycles != rep.cycles)
          return finish(fail(error, KVFPGA_E_RECORD, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, tag, length, start));
        if (crc != r->watch.crc)
          return finish(fail(error, KVFPGA_E_DIVERGED, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, KVFPGA_DIVERGED_OUTPUTS, crc, r->watch.crc));
        rep.checked = cycles;
        rep.checks++;
        break;
      }
      case kFull:
      case kEnd: {
        const uint64_t cycles = in.var();
        if (in.cut) break;
        if (tag == kEnd && cycles != rep.cycles)
          return finish(fail(error, KVFPGA_E_RECORD, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, tag, length, start));
        rep.recorded = cycles;
        rep.end = tag == kEnd ? KVFPGA_REPLAY_ENDED : KVFPGA_REPLAY_FULL;
        rep.used = in.at;
        return finish(KVFPGA_OK);
      }
      case kSend:
      case kReceive:
      case kStatus: {
        in.at = start;
        const Answer a = peek(*r);
        if (!a.tag) {
          in.cut = true;
          break;
        }
        return finish(fail(error, KVFPGA_E_DIVERGED, KVFPGA_KIND_BLOCK, a.block, KVFPGA_FIELD_NONE, KVFPGA_DIVERGED_UNASKED, tag, 0));
      }
      default: return finish(fail(error, KVFPGA_E_RECORD, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_NONE, tag, length, start));
    }
    if (in.cut) {
      in.at = start;
      break;
    }
    rep.used = in.at;
  }
  rep.end = KVFPGA_REPLAY_CUT;
  rep.used = in.at;
  return finish(KVFPGA_OK);
}

}  // extern "C"
