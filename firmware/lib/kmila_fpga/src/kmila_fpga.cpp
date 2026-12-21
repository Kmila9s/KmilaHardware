#include "kmila_fpga.h"

#include <string.h>

namespace kmila {

namespace {

uint32_t get32(const uint8_t* p) { return uint32_t(p[0]) | uint32_t(p[1]) << 8 | uint32_t(p[2]) << 16 | uint32_t(p[3]) << 24; }

void put16(uint8_t* p, uint32_t v) {
  p[0] = uint8_t(v);
  p[1] = uint8_t(v >> 8);
}

void put32(uint8_t* p, uint32_t v) {
  put16(p, v);
  put16(p + 2, v >> 16);
}

const uint8_t kAutorunMagic[4] = {'K', 'A', 'R', '1'};

}  // namespace

FpgaRun FpgaRun::read(const uint8_t* p) {
  FpgaRun r;
  r.mode = p[0];
  r.clock_port = p[1];
  r.milli_hz = get32(p + 2);
  r.cycles = get32(p + 6);
  return r;
}

void FpgaRun::write(uint8_t* p) const {
  p[0] = mode;
  p[1] = clock_port;
  put32(p + 2, milli_hz);
  put32(p + 6, cycles);
}

AckStatus check_run(const FpgaRun& run, const kvfpga* f, uint32_t min_milli_hz, uint32_t max_milli_hz, FpgaProblemRecord& p) {
  if (run.mode > kFpgaFree) return kBadArgument;
  if (!run.clocked()) return run.clock_port == kFpgaNoClock && run.cycles == 0 ? kOk : kBadArgument;
  if (run.mode == kFpgaTimer && (run.milli_hz < min_milli_hz || run.milli_hz > max_milli_hz)) return kBadFrequency;
  kvfpga_signal_info info;
  if (kvfpga_port(f, run.clock_port, &info) != KVFPGA_OK || info.direction != 0 || info.width != 1) {
    p.set(kProblemClockPort, kvfpga_port_count(f), run.clock_port);
    return kBadArgument;
  }
  return kOk;
}

AckStatus FpgaLoader::begin(uint32_t size, uint32_t crc, uint32_t capacity, FpgaProblemRecord& p) {
  active_ = false;
  if (size < KVFPGA_HEADER_BYTES) {
    kvfpga_error e = {KVFPGA_E_SHORT, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_IMAGE, 0, KVFPGA_HEADER_BYTES, size};
    p.set_core(kProblemCore, e);
    return kBitstreamBad;
  }
  if (size > capacity) {
    p.set(kProblemFlashFull, capacity, size);
    return kBitstreamTooBig;
  }
  active_ = true;
  size_ = size;
  crc_ = crc;
  received_ = 0;
  return kOk;
}

AckStatus FpgaLoader::chunk(uint32_t offset, uint32_t length, FpgaProblemRecord& p) {
  if (!active_) {
    p.set(kProblemNoLoad);
    return kBitstreamBad;
  }
  if (offset != received_ || length > size_ - received_) {
    // Past the end counts as out of order too: the next byte the board expects is the size.
    p.set(kProblemChunkOrder, received_, offset != received_ ? offset : offset + length);
    active_ = false;
    return kBitstreamBad;
  }
  received_ += length;
  return kOk;
}

AckStatus FpgaLoader::end(FpgaProblemRecord& p) {
  if (!active_) {
    p.set(kProblemNoLoad);
    return kBitstreamBad;
  }
  active_ = false;
  if (received_ != size_) {
    p.set(kProblemIncomplete, size_, received_);
    return kBitstreamBad;
  }
  return kOk;
}

AckStatus FpgaLoader::check_crc(uint32_t computed, FpgaProblemRecord& p) const {
  if (computed == crc_) return kOk;
  p.set(kProblemCrc, crc_, computed);
  return kBitstreamBad;
}

AckStatus plan_pins(const kvfpga* f, FpgaPinAllowed allowed, FpgaPin* out, size_t& count, FpgaProblemRecord& p) {
  count = 0;
  const uint32_t n = kvfpga_pin_count(f);
  for (uint32_t i = 0; i < n; i++) {
    kvfpga_pin_info pin;
    kvfpga_signal_info port;
    kvfpga_pin(f, i, &pin);
    kvfpga_port(f, pin.port, &port);  // the core checked the port and the bit when it opened the image
    const uint8_t mode = port.direction == 1                      ? uint8_t(kModeOutput)
                         : (pin.flags & KVFPGA_PIN_PULL_UP) != 0   ? uint8_t(kModeInputPullUp)
                         : (pin.flags & KVFPGA_PIN_PULL_DOWN) != 0 ? uint8_t(kModeInputPullDown)
                                                                   : uint8_t(kModeInput);
    bool twice = false;
    for (size_t k = 0; k < count; k++) twice = twice || out[k].gpio == pin.gpio;
    if (i >= kFpgaMaxPins || pin.gpio > 0xFF || twice || !allowed(uint8_t(pin.gpio), mode)) {
      p.set(kProblemPinNotAllowed, i, pin.gpio);
      return kPinNotAllowed;
    }
    FpgaPin& o = out[count++];
    o.gpio = uint8_t(pin.gpio);
    o.mode = mode;
    o.active_low = (pin.flags & KVFPGA_PIN_ACTIVE_LOW) != 0;
    o.port = pin.port;
    o.vector = port.vector;
    o.bit = pin.bit;
  }
  return kOk;
}

int32_t FpgaRunner::start(kvfpga* f, const FpgaPin* pins, size_t count, const FpgaRun& run, FpgaPinIo& io, uint32_t now_us,
                          uint32_t debounce_us, kvfpga_error* error) {
  if (kvfpga_reset(f, error) != KVFPGA_OK) return error->code;  // a new run starts from the design's power-up
  f_ = f;
  pins_ = pins;
  count_ = count;
  run_ = run;
  cycles_ = 0;
  clock_high_ = false;
  input_ports_ = 0;
  for (size_t i = 0; i < count; i++) {
    out_level_[i] = 0xFF;  // not written yet: the first write_outputs writes every output
    if (pins[i].output()) continue;
    debounce_[i].reset(io.read(pins[i].gpio), now_us, debounce_us);
    size_t slot = 0;
    while (slot < input_ports_ && inputs_[slot].port != pins[i].port) slot++;
    if (slot == input_ports_) {
      InputPort& in = inputs_[input_ports_++];
      kvfpga_signal_info info;
      kvfpga_port(f, pins[i].port, &info);
      in.port = pins[i].port;
      in.word_count = (info.width + 31) / 32 < kMaxPortWords ? (info.width + 31) / 32 : kMaxPortWords;
      kvfpga_read(f, info.vector, in.words, in.word_count);
    }
    input_slot_[i] = uint8_t(slot);
  }
  if (run_.clocked()) {
    const uint32_t low = 0;
    if (kvfpga_set_input(f_, run_.clock_port, &low, 1, error) != KVFPGA_OK) return error->code;
  }
  bool changed = false;
  if (int32_t s = read_inputs(io, now_us, changed, error)) return s;
  if (int32_t s = kvfpga_power_up(f_, error)) return s;
  write_outputs(io, true);
  return KVFPGA_OK;
}

int32_t FpgaRunner::read_inputs(FpgaPinIo& io, uint32_t now_us, bool& changed, kvfpga_error* error) {
  changed = false;
  for (size_t i = 0; i < count_; i++) {
    const FpgaPin& pin = pins_[i];
    if (pin.output()) continue;
    debounce_[i].feed(io.read(pin.gpio), now_us);
    const uint32_t word = pin.bit / 32, mask = 1u << (pin.bit % 32);
    InputPort& in = inputs_[input_slot_[i]];
    if (word >= in.word_count) continue;  // a bit past 256 in a wide port: plan_pins' ports are narrower in practice
    const uint32_t before = in.words[word];
    if (debounce_[i].level() ^ uint8_t(pin.active_low))
      in.words[word] |= mask;
    else
      in.words[word] &= ~mask;
    changed = changed || in.words[word] != before;
  }
  for (size_t s = 0; s < input_ports_; s++)
    if (kvfpga_set_input(f_, inputs_[s].port, inputs_[s].words, inputs_[s].word_count, error) != KVFPGA_OK) return error->code;
  return KVFPGA_OK;
}

void FpgaRunner::write_outputs(FpgaPinIo& io, bool force) {
  for (size_t i = 0; i < count_; i++) {
    const FpgaPin& pin = pins_[i];
    if (!pin.output()) continue;
    uint32_t words[kMaxPortWords] = {};
    const uint32_t word = pin.bit / 32;
    kvfpga_read(f_, pin.vector, words, word + 1 < kMaxPortWords ? word + 1 : kMaxPortWords);
    const uint8_t level = uint8_t(((word < kMaxPortWords ? words[word] : 0) >> (pin.bit % 32)) & 1u) ^ uint8_t(pin.active_low);
    if (force || level != out_level_[i]) {
      io.write(pin.gpio, level);
      out_level_[i] = level;
    }
  }
}

int32_t FpgaRunner::edge(bool rising, FpgaPinIo& io, uint32_t now_us, kvfpga_error* error) {
  bool changed = false;
  if (int32_t s = read_inputs(io, now_us, changed, error)) return s;
  const uint32_t level = rising ? 1u : 0u;
  if (kvfpga_set_input(f_, run_.clock_port, &level, 1, error) != KVFPGA_OK) return error->code;
  if (int32_t s = kvfpga_settle(f_, error)) return s;
  clock_high_ = rising;
  if (rising) cycles_++;
  write_outputs(io, false);
  return KVFPGA_OK;
}

int32_t FpgaRunner::poll(FpgaPinIo& io, uint32_t now_us, kvfpga_error* error) {
  bool changed = false;
  if (int32_t s = read_inputs(io, now_us, changed, error)) return s;
  if (!changed) return KVFPGA_OK;
  if (int32_t s = kvfpga_settle(f_, error)) return s;
  if (!run_.clocked()) cycles_++;
  write_outputs(io, false);
  return KVFPGA_OK;
}

AckStatus watch_reply(const kvfpga* f, uint64_t cycles, const FpgaPin* pins, size_t pin_count, FpgaPinIo& io,
                      const uint8_t* request, size_t request_length, uint8_t* out, size_t& out_length, FpgaProblemRecord& p) {
  if (request_length < 1 || request_length != 1 + 2 * size_t(request[0]) || request[0] == 0) return kBadLength;
  const uint32_t ports = kvfpga_port_count(f), watches = kvfpga_watch_count(f);
  const uint8_t n = request[0];
  size_t need = 9;
  constexpr uint32_t kPad = 0xFFFFFFFFu;  // in vectors[]: the signal is a pin's pad, read through io
  uint32_t vectors[kMaxBody / 2];
  uint32_t words[kMaxBody / 2];
  for (uint8_t i = 0; i < n; i++) {
    const uint32_t signal = uint32_t(request[1 + 2 * i]) | uint32_t(request[2 + 2 * i]) << 8;
    kvfpga_signal_info info;
    if (signal >= ports + watches + pin_count) return kBadArgument;
    if (signal < ports)
      kvfpga_port(f, signal, &info);
    else if (signal < ports + watches)
      kvfpga_watch(f, signal - ports, &info);
    else
      info.vector = kPad, info.width = 1;
    vectors[i] = info.vector;
    words[i] = (info.width + 31) / 32;
    need += 3 + 4 * size_t(words[i]);
  }
  if (need > kMaxBody) {
    p.set(kProblemWatchTooLong, uint32_t(kMaxBody), uint32_t(need));
    return kBadArgument;
  }
  put32(out, uint32_t(cycles));
  put32(out + 4, uint32_t(cycles >> 32));
  out[8] = n;
  size_t at = 9;
  for (uint8_t i = 0; i < n; i++) {
    out[at] = request[1 + 2 * i];
    out[at + 1] = request[2 + 2 * i];
    out[at + 2] = uint8_t(words[i]);
    at += 3;
    uint32_t value[kMaxBody / 4];
    const uint32_t signal = uint32_t(request[1 + 2 * i]) | uint32_t(request[2 + 2 * i]) << 8;
    if (vectors[i] == kPad)
      value[0] = io.read(pins[signal - ports - watches].gpio) & 1u;
    else
      kvfpga_read(f, vectors[i], value, words[i]);
    for (uint32_t k = 0; k < words[i]; k++, at += 4) put32(out + at, value[k]);
  }
  out_length = at;
  return kOk;
}

void write_status(const FpgaStatusInfo& s, uint8_t* out) {
  out[0] = s.state;
  put32(out + 1, s.size);
  put32(out + 5, s.crc);
  put32(out + 9, uint32_t(s.cycles));
  put32(out + 13, uint32_t(s.cycles >> 32));
  s.run.write(out + 17);
  out[27] = s.autorun;
  put16(out + 28, s.ports);
  put16(out + 30, s.watches);
  put32(out + 32, s.arena);
  put32(out + 36, s.heap_free);
  put32(out + 40, s.heap_block);
  put32(out + 44, s.space);
  out[48] = s.problem.problem;
  put32(out + 49, s.problem.expected);
  put32(out + 53, s.problem.got);
  const kvfpga_error& e = s.problem.core;
  const uint32_t core[7] = {uint32_t(e.code), e.kind, e.index, e.field, e.op, e.expected, e.got};
  for (int i = 0; i < 7; i++) put32(out + 57 + 4 * i, core[i]);
}

void AutorunRecord::write(uint8_t* out) const {
  memcpy(out, kAutorunMagic, 4);
  put32(out + 4, crc);
  run.write(out + 8);
}

bool AutorunRecord::read(const uint8_t* in, size_t length, AutorunRecord& out) {
  if (length != kBytes || memcmp(in, kAutorunMagic, 4) != 0) return false;
  out.crc = get32(in + 4);
  out.run = FpgaRun::read(in + 8);
  return true;
}

}  // namespace kmila
