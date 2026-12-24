#include "kmila_fpga.h"

#include <string.h>

namespace kmila {

namespace {

const uint8_t kAutorunMagic[4] = {'K', 'A', 'R', '1'};

}  // namespace

FpgaRun FpgaRun::read(const uint8_t* p) {
  FpgaRun r;
  r.mode = p[0];
  r.clock_port = p[1];
  r.milli_hz = get_u32(p + 2);
  r.cycles = get_u32(p + 6);
  return r;
}

void FpgaRun::write(uint8_t* p) const {
  p[0] = mode;
  p[1] = clock_port;
  put_u32(p + 2, milli_hz);
  put_u32(p + 6, cycles);
}

AckStatus check_run(const FpgaRun& run, const kvfpga* f, uint32_t min_milli_hz, uint32_t max_milli_hz, FpgaProblemRecord& p) {
  if (run.mode > kFpgaFree) return kBadArgument;
  if (!run.clocked()) {
    if (run.clock_port != kFpgaNoClock || run.cycles != 0) return kBadArgument;
    // A block takes its edge with the design's clock (D-HW31): without one, its ports would never move.
    return kvfpga_block_count(f) == 0 ? kOk : p.set(kProblemBlocksNeedClock, kvfpga_block_count(f), 0);
  }
  if (run.mode == kFpgaTimer && (run.milli_hz < min_milli_hz || run.milli_hz > max_milli_hz)) return kBadFrequency;
  kvfpga_signal_info info;
  if (kvfpga_port(f, run.clock_port, &info) != KVFPGA_OK || info.direction != 0 || info.width != 1) {
    return p.set(kProblemClockPort, kvfpga_port_count(f), run.clock_port);
  }
  return kOk;
}

AckStatus FpgaLoader::begin(uint32_t size, uint32_t crc, uint32_t capacity, FpgaProblemRecord& p) {
  active_ = false;
  if (size < KVFPGA_HEADER_BYTES) {
    kvfpga_error e = {KVFPGA_E_SHORT, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_IMAGE, 0, KVFPGA_HEADER_BYTES, size};
    return p.set_core(kProblemCore, e);
  }
  if (size > capacity) return p.set(kProblemFlashFull, capacity, size);
  active_ = true;
  size_ = size;
  crc_ = crc;
  received_ = 0;
  return kOk;
}

AckStatus FpgaLoader::chunk(uint32_t offset, uint32_t length, FpgaProblemRecord& p) {
  if (!active_) return p.set(kProblemNoLoad);
  if (offset != received_ || length > size_ - received_) {
    // Past the end counts as out of order too: the next byte the board expects is the size.
    active_ = false;
    return p.set(kProblemChunkOrder, received_, offset != received_ ? offset : offset + length);
  }
  received_ += length;
  return kOk;
}

AckStatus FpgaLoader::end(FpgaProblemRecord& p) {
  if (!active_) return p.set(kProblemNoLoad);
  active_ = false;
  return received_ != size_ ? p.set(kProblemIncomplete, size_, received_) : kOk;
}

AckStatus FpgaLoader::check_crc(uint32_t computed, FpgaProblemRecord& p) const {
  return computed == crc_ ? kOk : p.set(kProblemCrc, crc_, computed);
}

AckStatus plan_pins(const kvfpga* f, FpgaPinAllowed allowed, FpgaPin* out, size_t& count, FpgaProblemRecord& p) {
  count = 0;
  const uint32_t n = kvfpga_pin_count(f);
  for (uint32_t i = 0; i < n; i++) {
    kvfpga_pin_info pin;
    kvfpga_signal_info port;
    kvfpga_pin(f, i, &pin);
    kvfpga_port(f, pin.port, &port);  // the core checked the port and the bit when it opened the image
    // A port with an enable (format 4): an input with its pull while released, an output while driven.
    const bool enabled = port.direction == KVFPGA_DIR_TRISTATE || port.direction == KVFPGA_DIR_INOUT;
    const uint8_t mode = port.direction == KVFPGA_DIR_OUTPUT          ? uint8_t(kModeOutput)
                         : (pin.flags & KVFPGA_PIN_PULL_UP) != 0   ? uint8_t(kModeInputPullUp)
                         : (pin.flags & KVFPGA_PIN_PULL_DOWN) != 0 ? uint8_t(kModeInputPullDown)
                                                                   : uint8_t(kModeInput);
    bool twice = false;
    for (size_t k = 0; k < count; k++) twice = twice || out[k].gpio == pin.gpio;
    if (i >= kFpgaMaxPins || pin.gpio > 0xFF || twice || !allowed(uint8_t(pin.gpio), mode) ||
        (enabled && !allowed(uint8_t(pin.gpio), uint8_t(kModeOutput))))
      return p.set(kProblemPinNotAllowed, i, pin.gpio);
    FpgaPin& o = out[count++];
    o.gpio = uint8_t(pin.gpio);
    o.mode = mode;
    o.active_low = (pin.flags & KVFPGA_PIN_ACTIVE_LOW) != 0;
    o.port = pin.port;
    o.vector = port.vector;
    o.bit = pin.bit;
    o.enabled = enabled ? uint8_t(port.direction) : uint8_t(0);
    o.raw = port.direction == KVFPGA_DIR_INOUT;  // a line the design shares, not a button: no debounce
  }
  return kOk;
}

AckStatus plan_block_pins(const kvfpga* f, FpgaPinAllowed allowed, FpgaPin* pins, size_t pin_count,
                          FpgaBlockPin* out, size_t& count, FpgaProblemRecord& p) {
  count = 0;
  const uint32_t blocks = kvfpga_block_count(f);
  for (uint32_t b = 0; b < blocks; b++) {
    kvfpga_block_info block;
    kvfpga_block(f, b, &block);
    for (uint32_t k = block.first_param; k < block.first_param + block.param_count; k++) {
      kvfpga_param_info param;
      if (kvfpga_param(f, k, &param) != KVFPGA_OK || param.kind != KVFPGA_PARAM_PIN) continue;
      const bool input = (param.flags & KVFPGA_PIN_INPUT) != 0;
      bool taken = false;
      for (size_t i = 0; i < pin_count; i++) {
        if (pins[i].gpio != param.value) continue;
        taken = taken || input || pins[i].writes();
        pins[i].raw = !input && !pins[i].writes();  // the design reads the pad its block drives
      }
      for (size_t i = 0; i < count; i++) taken = taken || (out[i].gpio == param.value && out[i].block != b);
      if (count >= kFpgaMaxBlockPins || param.value < 0 || param.value > 0xFF || taken ||
          !allowed(uint8_t(param.value), input ? uint8_t(kModeInput) : uint8_t(kModeOutput)))
        return p.set(kProblemBlockPin, b, uint32_t(param.value));
      out[count++] = FpgaBlockPin{uint8_t(param.value), input, b};
    }
  }
  return kOk;
}

int32_t FpgaRunner::start(kvfpga* f, const FpgaPin* pins, size_t count, const FpgaRun& run, FpgaPinIo& io, uint32_t now_us,
                          uint32_t debounce_us, kvfpga_error* error) {
  if (kvfpga_reset(f, error) != KVFPGA_OK) return error->code;  // a new run starts from the design's power-up
  blocks_ = nullptr;
  if (block_arena_) {
    // The reset put the blocks' outputs back to the image's values: the blocks open again at power-up (tx_ready 1).
    blocks_ = kvfpga_blocks_open(f, block_arena_, block_arena_bytes_, error);
    if (!blocks_) return error->code;
  }
  recorder_ = nullptr;
  if (record_arena_) {
    recorder_ = kvfpga_recorder_open(f, record_arena_, record_arena_bytes_, record_buffer_, &record_info_, error);
    if (!recorder_) return error->code;
  }
  edge_io_ = recorder_ ? kvfpga_recorder_io(recorder_, block_io_) : block_io_;
  f_ = f;
  pins_ = pins;
  count_ = count;
  run_ = run;
  cycles_ = 0;
  clock_high_ = false;
  input_ports_ = output_ports_ = 0;
  for (size_t i = 0; i < count; i++) {
    out_level_[i] = 0xFF;  // not written yet: the first write_outputs writes every output
    driving_[i] = 0;       // a pin with an enable starts released (the input its plan set up)
    if (pins[i].writes()) out_slot_[i] = slot_of(pins[i], true, outputs_, output_ports_);
    if (!pins[i].reads()) continue;
    debounce_[i].reset(io.read(pins[i].gpio), now_us, pins[i].raw ? 0 : debounce_us);
    slot_[i] = slot_of(pins[i], false, inputs_, input_ports_);
  }
  if (run_.clocked()) {
    const uint32_t low = 0;
    if (kvfpga_set_input(f_, run_.clock_port, &low, 1, error) != KVFPGA_OK) return error->code;
  }
  bool changed = false;
  if (int32_t s = read_inputs(io, now_us, changed, error)) return s;
  if (recorder_) kvfpga_recorder_step(recorder_, KVFPGA_STEP_POWER_UP);
  if (int32_t s = kvfpga_power_up(f_, error)) return s;
  if (recorder_) kvfpga_recorder_settled(recorder_);
  write_outputs(io, true);
  return KVFPGA_OK;
}

uint8_t FpgaRunner::slot_of(const FpgaPin& pin, bool driven, PortWords* ports, size_t& used) {
  size_t slot = 0;
  while (slot < used && ports[slot].port != pin.port) slot++;
  if (slot == used) {
    PortWords& p = ports[used++];
    kvfpga_signal_info info;
    kvfpga_port(f_, pin.port, &info);
    kvfpga_driver_info driver = {info.vector, 0};  // the enable is read only for a pin with one (FpgaPin::enabled)
    if (driven && pin.enabled != 0) kvfpga_driver(f_, pin.port, &driver);  // the core checked it when it opened the image
    p.port = pin.port;
    p.vector = driver.data;
    p.enable = driver.enable;
    p.word_count = (info.width + 31) / 32 < kMaxPortWords ? (info.width + 31) / 32 : kMaxPortWords;
    kvfpga_read(f_, info.vector, p.words, p.word_count);  // an input's port starts as the design has it
  }
  return uint8_t(slot);
}

int32_t FpgaRunner::read_inputs(PinIo& io, uint32_t now_us, bool& changed, kvfpga_error* error) {
  uint64_t dirty = 0;  // a bit per input port (at most kFpgaMaxPins = 64)
  for (size_t i = 0; i < count_; i++) {
    const FpgaPin& pin = pins_[i];
    // An inout the design drives reads its own level back: its outside value stays the one it had when released.
    if (!pin.reads() || driving_[i]) continue;
    debounce_[i].feed(io.read(pin.gpio), now_us);
    const uint32_t word = pin.bit / 32, mask = 1u << (pin.bit % 32);
    PortWords& in = inputs_[slot_[i]];
    if (word >= in.word_count) continue;  // a bit past 256 in a wide port: plan_pins' ports are narrower in practice
    const uint32_t before = in.words[word];
    if (debounce_[i].level() ^ uint8_t(pin.active_low))
      in.words[word] |= mask;
    else
      in.words[word] &= ~mask;
    if (in.words[word] != before) dirty |= uint64_t(1) << slot_[i];
  }
  changed = dirty != 0;
  // Only the runner sets an input port (the compiler drives none from inside the design): one that did not change
  // already holds these words.
  for (size_t s = 0; s < input_ports_; s++)
    if ((dirty >> s & 1u) != 0) {
      if (kvfpga_set_input(f_, inputs_[s].port, inputs_[s].words, inputs_[s].word_count, error) != KVFPGA_OK) return error->code;
      if (recorder_) kvfpga_recorder_input(recorder_, inputs_[s].port, inputs_[s].words, inputs_[s].word_count);
    }
  return KVFPGA_OK;
}

void FpgaRunner::write_outputs(FpgaPinIo& io, bool force) {
  for (size_t s = 0; s < output_ports_; s++) kvfpga_read(f_, outputs_[s].vector, outputs_[s].words, outputs_[s].word_count);
  uint32_t enable[kMaxPortWords];
  size_t enable_slot = kFpgaMaxPins;  // the output slot whose enable is in enable[]: read once for a bus's pins in a row
  for (size_t i = 0; i < count_; i++) {
    const FpgaPin& pin = pins_[i];
    if (!pin.writes()) continue;
    const PortWords& out = outputs_[out_slot_[i]];
    const uint32_t word = pin.bit / 32, shift = pin.bit % 32;
    const uint8_t level = uint8_t(((word < out.word_count ? out.words[word] : 0) >> shift) & 1u) ^ uint8_t(pin.active_low);
    bool on = true;
    if (pin.enabled != 0) {
      if (enable_slot != out_slot_[i]) {
        kvfpga_read(f_, out.enable, enable, out.word_count);
        enable_slot = out_slot_[i];
      }
      on = word < out.word_count && ((enable[word] >> shift) & 1u) != 0;
      if (!on && (force || driving_[i])) {  // released before its register takes a new level: no glitch
        io.drive(pin.gpio, false);
        driving_[i] = 0;
      }
    }
    if (force || level != out_level_[i]) {
      io.write(pin.gpio, level);
      out_level_[i] = level;
    }
    if (on && pin.enabled != 0 && (force || !driving_[i])) {  // its level is in the register before its driver goes on
      io.drive(pin.gpio, true);
      driving_[i] = 1;
    }
  }
}

int32_t FpgaRunner::edge(bool rising, FpgaPinIo& io, uint32_t now_us, kvfpga_error* error) {
  bool changed = false;
  if (int32_t s = read_inputs(io, now_us, changed, error)) return s;
  const uint32_t level = rising ? 1u : 0u;
  if (recorder_) kvfpga_recorder_step(recorder_, rising ? KVFPGA_STEP_RISE : KVFPGA_STEP_FALL);
  if (rising && blocks_) {
    if (int32_t s = kvfpga_blocks_edge(blocks_, run_.clock_port, edge_io_, error)) return s;
  } else {
    if (kvfpga_set_input(f_, run_.clock_port, &level, 1, error) != KVFPGA_OK) return error->code;
    if (int32_t s = kvfpga_settle(f_, error)) return s;
  }
  if (recorder_) kvfpga_recorder_settled(recorder_);
  clock_high_ = rising;
  if (rising) cycles_++;
  write_outputs(io, false);
  return KVFPGA_OK;
}

int32_t FpgaRunner::poll(FpgaPinIo& io, uint32_t now_us, kvfpga_error* error) {
  bool changed = false;
  if (int32_t s = read_inputs(io, now_us, changed, error)) return s;
  if (!changed) return KVFPGA_OK;
  if (recorder_) kvfpga_recorder_step(recorder_, KVFPGA_STEP_SETTLE);
  if (int32_t s = kvfpga_settle(f_, error)) return s;
  if (recorder_) kvfpga_recorder_settled(recorder_);
  if (!run_.clocked()) cycles_++;
  write_outputs(io, false);
  return KVFPGA_OK;
}

kvfpga_record_info board_record_info(uint32_t kbit_crc, const FpgaRun& run, uint32_t check_every, uint8_t major,
                                     uint8_t minor, uint8_t patch) {
  kvfpga_record_info info = {};
  info.kbit_crc = kbit_crc;
  info.clock_port = run.clocked() ? run.clock_port : KVFPGA_NO_CLOCK;
  info.check_every = check_every;
  run.write(info.host);
  info.host[kFpgaRunBody] = major;
  info.host[kFpgaRunBody + 1] = minor;
  info.host[kFpgaRunBody + 2] = patch;
  info.host_length = kFpgaRunBody + 3;
  return info;
}

AckStatus record_reply(kvfpga_recorder* r, uint64_t from, uint8_t* out, size_t& length, kvfpga_error* e) {
  uint64_t cycles = 0;
  uint32_t state = kRecordNone, n = 0, held = 0;
  if (r) {
    if (kvfpga_recorder_read(r, from, out + kFpgaRecordHeader, uint32_t(kMaxBody - kFpgaRecordHeader), &n, e) != KVFPGA_OK)
      return kBadArgument;
    state = kvfpga_recorder_state(r, &cycles);
    held = kvfpga_recorder_pending(r);
  }
  out[0] = uint8_t(state);
  put_u32(out + 1, uint32_t(cycles));
  put_u32(out + 5, uint32_t(cycles >> 32));
  put_u32(out + 9, held - n);
  length = kFpgaRecordHeader + n;
  return kOk;
}

AckStatus watch_reply(const kvfpga* f, uint64_t cycles, const FpgaPin* pins, size_t pin_count, PinIo& io,
                      const uint8_t* request, size_t request_length, uint8_t* out, size_t& out_length, FpgaProblemRecord& p) {
  if (request_length < 1 || request_length != 1 + 2 * size_t(request[0]) || request[0] == 0) return kBadLength;
  const uint32_t ports = kvfpga_port_count(f), watches = kvfpga_watch_count(f);
  const uint8_t n = request[0];
  size_t need = 9;
  uint32_t signals[kMaxBody / 2], vectors[kMaxBody / 2], words[kMaxBody / 2];
  for (uint8_t i = 0; i < n; i++) {
    const uint32_t signal = get_u16(request + 1 + 2 * i);
    kvfpga_signal_info info;
    if (signal >= ports + watches + pin_count) return kBadArgument;
    if (signal < ports)
      kvfpga_port(f, signal, &info);
    else if (signal < ports + watches)
      kvfpga_watch(f, signal - ports, &info);
    else
      info.vector = 0, info.width = 1;  // a pin's pad: read through io
    signals[i] = signal;
    vectors[i] = info.vector;
    words[i] = (info.width + 31) / 32;
    need += 3 + 4 * size_t(words[i]);
  }
  if (need > kMaxBody) return p.set(kProblemWatchTooLong, uint32_t(kMaxBody), uint32_t(need));
  put_u32(out, uint32_t(cycles));
  put_u32(out + 4, uint32_t(cycles >> 32));
  out[8] = n;
  size_t at = 9;
  for (uint8_t i = 0; i < n; i++) {
    out[at] = request[1 + 2 * i];
    out[at + 1] = request[2 + 2 * i];
    out[at + 2] = uint8_t(words[i]);
    at += 3;
    uint32_t value[kMaxBody / 4];
    if (signals[i] >= ports + watches)
      value[0] = io.read(pins[signals[i] - ports - watches].gpio) & 1u;
    else
      kvfpga_read(f, vectors[i], value, words[i]);
    for (uint32_t k = 0; k < words[i]; k++, at += 4) put_u32(out + at, value[k]);
  }
  out_length = at;
  return kOk;
}

void write_status(const FpgaStatusInfo& s, uint8_t* out) {
  out[0] = s.state;
  put_u32(out + 1, s.size);
  put_u32(out + 5, s.crc);
  put_u32(out + 9, uint32_t(s.cycles));
  put_u32(out + 13, uint32_t(s.cycles >> 32));
  s.run.write(out + 17);
  out[27] = s.autorun;
  put_u16(out + 28, s.ports);
  put_u16(out + 30, s.watches);
  put_u32(out + 32, s.arena);
  put_u32(out + 36, s.heap_free);
  put_u32(out + 40, s.heap_block);
  put_u32(out + 44, s.space);
  out[48] = s.problem.problem;
  put_u32(out + 49, s.problem.expected);
  put_u32(out + 53, s.problem.got);
  const kvfpga_error& e = s.problem.core;
  const uint32_t core[7] = {uint32_t(e.code), e.kind, e.index, e.field, e.op, e.expected, e.got};
  for (int i = 0; i < 7; i++) put_u32(out + 57 + 4 * i, core[i]);
}

void AutorunRecord::write(uint8_t* out) const {
  memcpy(out, kAutorunMagic, 4);
  put_u32(out + 4, crc);
  run.write(out + 8);
}

bool AutorunRecord::read(const uint8_t* in, size_t length, AutorunRecord& out) {
  if (length != kBytes || memcmp(in, kAutorunMagic, 4) != 0) return false;
  out.crc = get_u32(in + 4);
  out.run = FpgaRun::read(in + 8);
  return true;
}

}  // namespace kmila
