// The virtual FPGA on the board (docs/PROTOCOLO.md «FPGA en la placa»; M-FPGA-placa, V6): the plain logic the
// firmware wires to the ESP32 — the load in chunks, FPGA_RUN's settings, the pins of a .kbit, the runner that moves
// the design's pins one edge at a time, the status and watch bodies and the autorun record. Kmila does not take the
// board (D-HW29): the runner touches only the pins of the .kbit. Plain C++ without Arduino headers, tested natively
// against the core (pio test -e native -f test_fpga).
#pragma once
#include <stddef.h>
#include <stdint.h>

#include "kmila_debounce.h"
#include "kvfpga_record.h"
#include "kmila_pins.h"
#include "kmila_proto.h"
#include "kvfpga.h"
#include "kvfpga_blocks.h"

namespace kmila {

// The ACK status an FPGA order that met `problem` answers (the table of «FPGA en la placa»): each problem has one.
inline AckStatus fpga_ack_for(uint8_t problem) {
  switch (problem) {
    case kProblemNone: return kOk;
    case kProblemFlashFull:
    case kProblemRamFull: return kBitstreamTooBig;
    case kProblemFlash: return kFpgaStorage;
    case kProblemNothingStored: return kFpgaEmpty;
    case kProblemPinNotAllowed:
    case kProblemBlockPin: return kPinNotAllowed;
    case kProblemPinInUse:
    case kProblemBlockPinInUse: return kPinInUse;
    case kProblemClockPort:
    case kProblemWatchTooLong:
    case kProblemBlocksNeedClock: return kBadArgument;
    case kProblemBlockStart: return kNotSupported;
    default: return kBitstreamBad;  // the load's (1-5) and a run the core stopped (14)
  }
}

// The last problem the board met with its FPGA, as FPGA_STATUS_REPLY carries it (the table of «FPGA en la placa»).
struct FpgaProblemRecord {
  uint8_t problem = kProblemNone;
  uint32_t expected = 0;
  uint32_t got = 0;
  kvfpga_error core = {};

  // The problem, with its numbers; returns the order's ACK status for it.
  AckStatus set(uint8_t what, uint32_t expected_value = 0, uint32_t got_value = 0) {
    problem = what;
    expected = expected_value;
    got = got_value;
    core = kvfpga_error{};
    return fpga_ack_for(what);
  }
  AckStatus set_core(uint8_t what, const kvfpga_error& error) {
    set(what);
    core = error;
    return fpga_ack_for(what);
  }
};

// The 10 bytes of FPGA_RUN (also after FPGA_AUTORUN's first byte); all zeros before a design first runs, as
// FPGA_STATUS_REPLY then says.
struct FpgaRun {
  uint8_t mode = kFpgaTimer;
  uint8_t clock_port = 0;
  uint32_t milli_hz = 0;
  uint32_t cycles = 0;  // 0: no limit

  static FpgaRun read(const uint8_t* p);
  void write(uint8_t* p) const;
  bool clocked() const { return mode != kFpgaFree; }
};

// Whether `run` fits the open design and the board's timer range: kOk, or the status to answer (with the problem when
// the table has one: 11 for a clock port that is not a 1-bit input).
AckStatus check_run(const FpgaRun& run, const kvfpga* f, uint32_t min_milli_hz, uint32_t max_milli_hz, FpgaProblemRecord& p);

// A load in chunks: FPGA_LOAD_BEGIN, FPGA_LOAD in order, FPGA_LOAD_END. The caller keeps the bytes (the flash); this
// keeps the order and the counts, and says the problem of each refusal.
class FpgaLoader {
 public:
  // kOk, or kBitstreamBad (shorter than a .kbit header: the core's KVFPGA_E_SHORT) or kBitstreamTooBig (problem 6).
  AckStatus begin(uint32_t size, uint32_t crc, uint32_t capacity, FpgaProblemRecord& p);
  // kOk when this chunk is the next one and fits in the size announced (the caller then writes it); else kBitstreamBad
  // with problem 2 (no load started) or 1 (out of order, or past the end).
  AckStatus chunk(uint32_t offset, uint32_t length, FpgaProblemRecord& p);
  // kOk when every byte came; else kBitstreamBad with problem 2 or 3. The load is over either way.
  AckStatus end(FpgaProblemRecord& p);
  // After end(): kOk when the bytes read back give the CRC32 announced; else kBitstreamBad with problem 4.
  AckStatus check_crc(uint32_t computed, FpgaProblemRecord& p) const;
  void cancel() { active_ = false; }
  bool active() const { return active_; }
  uint32_t size() const { return size_; }
  uint32_t crc() const { return crc_; }

 private:
  bool active_ = false;
  uint32_t size_ = 0;
  uint32_t crc_ = 0;
  uint32_t received_ = 0;
};

// One board pin of the open design: its GPIO, its PinMode (the port's direction; an input with the .kbit's pull), its
// polarity, and the port and bit it carries. A port with an enable (format 4, D-HW38) drives its pin while the bit's
// enable is 1 and releases it otherwise: its mode is the input's it is meanwhile, with the .kbit's pull. A tri-state
// output's pin is not read; an inout's is, as its outside value, while the design releases it.
struct FpgaPin {
  uint8_t gpio;
  uint8_t mode;  // PinMode: kModeInput, kModeInputPullUp, kModeInputPullDown or kModeOutput
  bool active_low;
  uint32_t port;
  uint32_t vector;
  uint32_t bit;
  bool raw = false;  // an input on a pad the design's block drives (plan_block_pins), or an inout's: read as it is, no debounce
  uint8_t enabled = 0;  // KVFPGA_DIR_TRISTATE or KVFPGA_DIR_INOUT for a port with an enable; 0 for an input or an output
  // Always driven: an output's pin.
  bool output() const { return mode == kModeOutput; }
  // The runner writes it: an output's pin, or one with an enable.
  bool writes() const { return output() || enabled != 0; }
  // The runner reads it into its port: an input's pin, or an inout's.
  bool reads() const { return !output() && enabled != KVFPGA_DIR_TRISTATE; }
};
constexpr size_t kFpgaMaxPins = 64;

// Whether the board lets the design use `gpio` in PinMode `mode` (the firmware's lists: not reserved, can drive, has
// that pull), as CONFIG_PIN checks it.
using FpgaPinAllowed = bool (*)(uint8_t gpio, uint8_t mode);

// The pins of the open design into out[kFpgaMaxPins]: kOk, or kPinNotAllowed with problem 10 (the pin's index, its GPIO)
// for one the board does not allow in its mode, one GPIO given twice, or more pins than a board has.
AckStatus plan_pins(const kvfpga* f, FpgaPinAllowed allowed, FpgaPin* out, size_t& count, FpgaProblemRecord& p);

// One pin of a board block (format 2): its GPIO, whether the block reads it (KVFPGA_PIN_INPUT), and its block.
struct FpgaBlockPin {
  uint8_t gpio;
  bool input;
  uint32_t block;
};
constexpr size_t kFpgaMaxBlockPins = 16;

// The pins of the open design's blocks into out[kFpgaMaxBlockPins]: kOk, or kPinNotAllowed with problem 16 (the block,
// its GPIO) for one the board does not allow in its role, one a port's pin (`pins`, plan_pins's) or another block has,
// or more than out holds. A block's own two pins on one GPIO are its loopback (UART tx = rx) and pass, and so does a
// port's input pin on a GPIO the block drives: the design reads its block's pad (that pin becomes `raw`).
AckStatus plan_block_pins(const kvfpga* f, FpgaPinAllowed allowed, FpgaPin* pins, size_t pin_count,
                          FpgaBlockPin* out, size_t& count, FpgaProblemRecord& p);

// The pads as the FPGA on the board drives them: what PinIo reads and writes, and a pad's driver on or off (a pin with
// an enable, D-HW38: off, it is the input its plan set up, with its pull).
class FpgaPinIo : public PinIo {
 public:
  virtual void drive(uint8_t pin, bool on) = 0;

 protected:
  ~FpgaPinIo() = default;
};

// Runs an open design on the board's pins: each input pin feeds its bit (debounced when debounce_us > 0, as the
// bridge's debug variant does), each output pin follows its bit and is written only when it changes. A pin with an
// enable gets its level before its driver goes on, and its driver goes off before a new level (no glitch either way);
// an inout's pin feeds its outside value only while the design releases it (driven, the design reads its own data).
// Only the pins of the plan are touched. In the clocked modes the clock port is the runner's: one edge at a time (edge()), and poll()
// between edges lets an asynchronous input (a reset) act at once; in the free mode there is no generated clock, only
// poll().
class FpgaRunner {
 public:
  // Up to this many words in an input port with pins (256 bits).
  static constexpr uint32_t kMaxPortWords = 8;

  // The input pins read, the design powered up with them (the clock low), the outputs written. A core error stops it.
  int32_t start(kvfpga* f, const FpgaPin* pins, size_t count, const FpgaRun& run, FpgaPinIo& io, uint32_t now_us,
                uint32_t debounce_us, kvfpga_error* error);
  // Clocked modes: the inputs read, the clock port to `rising`, the design settled, the outputs written. A rising edge
  // is a new cycle.
  int32_t edge(bool rising, FpgaPinIo& io, uint32_t now_us, kvfpga_error* error);
  // The inputs read; when one changed, the design settled and the outputs written. In the free mode each change counts
  // as a cycle (FPGA_STATUS_REPLY's cycles).
  int32_t poll(FpgaPinIo& io, uint32_t now_us, kvfpga_error* error);
  // The design's board blocks (HW-E6, kvfpga_blocks.h), run at each rising edge with `io` by kvfpga_blocks_edge
  // (D-HW31). start() opens them in `arena` (kvfpga_blocks_measure bytes)
  // after the design's reset, so every run starts with them at power-up. A null arena: none. Set before start();
  // `arena` and `io` outlive the runs.
  void set_blocks(void* arena, uint32_t arena_bytes, const kvfpga_block_io* io) {
    block_arena_ = arena;
    block_arena_bytes_ = arena_bytes;
    block_io_ = io;
    blocks_ = nullptr;
  }
  // Record the next runs (HW-E7, kvfpga_record.h): start() opens a recorder in `arena` (kvfpga_recorder_measure of the
  // design and `buffer_bytes`) with `info`, after the design's reset and its blocks, so the replay starts where the run
  // does. A null arena: no recording. Set before start(); `arena` outlives the runs.
  void set_recording(void* arena, uint32_t arena_bytes, uint32_t buffer_bytes, const kvfpga_record_info* info) {
    record_arena_ = arena;
    record_arena_bytes_ = arena_bytes;
    record_buffer_ = buffer_bytes;
    if (info) record_info_ = *info;
    recorder_ = nullptr;
  }
  // The recorder of the last run, while its stream is read; null when it did not record.
  kvfpga_recorder* recorder() { return recorder_; }
  // The run is over: its recording ends (the last check and the end record).
  void end_recording() {
    if (recorder_) kvfpga_recorder_end(recorder_);
  }
  // The cycles of the last run (FPGA_STATUS_REPLY's and FPGA_WATCH's); 0 before any run of the open design.
  uint64_t cycles() const { return cycles_; }
  // The design closed: no run of it to count.
  void clear() { cycles_ = 0; }
  // The run asked for a number of cycles and they are done (after the falling edge of the last one).
  bool done() const { return run_.cycles != 0 && cycles_ >= run_.cycles && !clock_high_; }

 private:
  // The words of one port with pins: an input's as the pins set them (an inout's outside value), an output's as last
  // read (once an edge; a port with an enable: its data, and the vector of its enable).
  struct PortWords {
    uint32_t port;
    uint32_t vector;
    uint32_t words[kMaxPortWords];
    uint32_t word_count;
    uint32_t enable;  // kNoEnable, or the enable's vector (kvfpga_driver)
  };
  static constexpr uint32_t kNoEnable = 0xFFFFFFFFu;
  // `changed`: an input pin's bit is not what the design had; only the ports that changed go to the core.
  int32_t read_inputs(PinIo& io, uint32_t now_us, bool& changed, kvfpga_error* error);
  void write_outputs(FpgaPinIo& io, bool force);
  // The slot of `pin`'s port in ports[] (added, with its width from the core, the first time): its input's words, or
  // with `driven` the words the design drives on it (a port with an enable: its data, and its enable).
  uint8_t slot_of(const FpgaPin& pin, bool driven, PortWords* ports, size_t& used);

  kvfpga* f_ = nullptr;
  void* block_arena_ = nullptr;
  uint32_t block_arena_bytes_ = 0;
  kvfpga_blocks* blocks_ = nullptr;
  const kvfpga_block_io* block_io_ = nullptr;
  const kvfpga_block_io* edge_io_ = nullptr;  // block_io_, or the recorder's around it
  void* record_arena_ = nullptr;
  uint32_t record_arena_bytes_ = 0, record_buffer_ = 0;
  kvfpga_record_info record_info_ = {};
  kvfpga_recorder* recorder_ = nullptr;
  const FpgaPin* pins_ = nullptr;
  size_t count_ = 0;
  FpgaRun run_;
  uint64_t cycles_ = 0;
  bool clock_high_ = false;
  Debouncer debounce_[kFpgaMaxPins];
  uint8_t out_level_[kFpgaMaxPins];
  uint8_t driving_[kFpgaMaxPins];  // a pin with an enable: 1 while its driver is on
  uint8_t slot_[kFpgaMaxPins];      // the PortWords of each pin that reads, in inputs_
  uint8_t out_slot_[kFpgaMaxPins];  // the PortWords of each pin that writes, in outputs_
  PortWords inputs_[kFpgaMaxPins];
  size_t input_ports_ = 0;
  PortWords outputs_[kFpgaMaxPins];
  size_t output_ports_ = 0;
};

// The first record of a run recorded on the board (docs/GRABACION.md): the stored .kbit's CRC32, the clock (none in
// the free mode), a check of the outputs every `check_every` cycles, and as host bytes FPGA_RUN's 10 and the
// firmware's version (3).
kvfpga_record_info board_record_info(uint32_t kbit_crc, const FpgaRun& run, uint32_t check_every, uint8_t major,
                                     uint8_t minor, uint8_t patch);

// FPGA_RECORD_REPLY (revision 5) into out[kMaxBody] (`length`) for a read from byte `from` of the stream: the state, the
// cycles recorded, the bytes written after the ones it carries, then the stream from `from` (kvfpga_recorder_read: the
// bytes before it released, these held until a later read). `r` null: the last run did not record (state 0, nothing).
// kOk, or kBadArgument with `e` when `from` is outside what the recorder holds.
AckStatus record_reply(kvfpga_recorder* r, uint64_t from, uint8_t* out, size_t& length, kvfpga_error* e);

// FPGA_WATCH: the reply body (cycles, n, then each signal with its words) for `request` (n, then n × signal u16) into
// out[kMaxBody]. A signal numbers the design's ports, then its watches, then the .kbit's pins (`pins`): a pin's value is
// its pad's level as `io` reads it (one word, bit 0; 1 = high, before any polarity). kOk with its length; kBadLength for
// a request of the wrong length; kBadArgument for a signal past them all; kBadArgument with problem 13 when the answer
// would not fit in a frame.
AckStatus watch_reply(const kvfpga* f, uint64_t cycles, const FpgaPin* pins, size_t pin_count, PinIo& io,
                      const uint8_t* request, size_t request_length, uint8_t* out, size_t& out_length, FpgaProblemRecord& p);

// What FPGA_STATUS_REPLY says (kFpgaStatusBody bytes, «FPGA en la placa»).
struct FpgaStatusInfo {
  uint8_t state = kFpgaStateEmpty;
  uint32_t size = 0;
  uint32_t crc = 0;
  uint64_t cycles = 0;
  FpgaRun run;
  uint8_t autorun = kAutorunOff;
  uint16_t ports = 0;
  uint16_t watches = 0;
  uint32_t arena = 0;
  uint32_t heap_free = 0;
  uint32_t heap_block = 0;
  uint32_t space = 0;
  FpgaProblemRecord problem;
};
void write_status(const FpgaStatusInfo& s, uint8_t* out);

// The autorun kept in the flash: the run's settings, for the bitstream of this CRC32 only.
struct AutorunRecord {
  static constexpr size_t kBytes = 18;
  uint32_t crc = 0;
  FpgaRun run;
  void write(uint8_t* out) const;
  // False for bytes that are not a record (another length, another magic).
  static bool read(const uint8_t* in, size_t length, AutorunRecord& out);
};

}  // namespace kmila
