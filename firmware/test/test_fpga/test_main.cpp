// The FPGA on the board's plain logic (lib/kmila_fpga, docs/PROTOCOLO.md «FPGA en la placa») against the real core:
// the load in chunks and each refusal's problem, FPGA_RUN's checks, the pins of a .kbit the PC linked for the board
// (conformance/kvfpga/board/counter8-esp32.kbit: the bench's 8-bit counter, cout[0..3] on LED, GPIO4, GPIO16, GPIO17
// and n_rst on BOOT), the runner on fake pins (only the .kbit's pins are touched, D-HW29), the watch and status bodies
// against conformance/frames.txt, and the autorun record. With the board's blocks (HW-E6): uart_probe-esp32.kbit (its
// UART with tx and rx on GPIO4) plans its pins, refuses free mode, and runs its echo through the runner. With ports
// that have an enable (HW-E10, D-HW38): open_drain-esp32.kbit (sda, an inout on GPIO13 with its pull-up; pull_low on
// BOOT; level on the LED) and tri_buffer-esp32.kbit (y = a when oe, else released, on GPIO13 with its pull-down).
// Run: pio test -e native -f test_fpga (from firmware/).
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unity.h>

#include <string>
#include <vector>

#include "../conformance.h"
#include "kmila_fpga.h"

using namespace kmila;

namespace {

char message[400];

// The .kbit, 4-byte aligned as the core reads it in place, and its arena.
std::vector<uint32_t> image_words;
uint32_t image_bytes = 0;
std::vector<uint64_t> arena;

const uint8_t* image() { return reinterpret_cast<const uint8_t*>(image_words.data()); }

// A .kbit of conformance/kvfpga/board into `words` (4-byte aligned), its size into `bytes`.
void read_kbit(const char* name, std::vector<uint32_t>& words, uint32_t& bytes) {
  char path[160];
  snprintf(path, sizeof path, "../conformance/kvfpga/board/%s", name);
  FILE* file = fopen(path, "rb");
  if (!file) {
    snprintf(message, sizeof message, "cannot open %s (run from firmware/; the host's FpgaBoardLinkTests rebuilds it)", path);
    TEST_FAIL_MESSAGE(message);
  }
  fseek(file, 0, SEEK_END);
  bytes = uint32_t(ftell(file));
  fseek(file, 0, SEEK_SET);
  words.assign((bytes + 3) / 4, 0);
  size_t got = fread(words.data(), 1, bytes, file);
  fclose(file);
  snprintf(message, sizeof message, "%s was not read whole", path);
  TEST_ASSERT_EQUAL_MESSAGE(bytes, got, message);
}

void load_kbit() { read_kbit("counter8-esp32.kbit", image_words, image_bytes); }

kvfpga* open_counter() {
  uint32_t need = 0;
  kvfpga_error e = {};
  int32_t s = kvfpga_measure(image(), image_bytes, &need, &e);
  snprintf(message, sizeof message, "kvfpga_measure of counter8-esp32.kbit: status %d", int(s));
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, s, message);
  arena.assign((need + 7) / 8, 0);
  kvfpga* f = kvfpga_open(image(), image_bytes, arena.data(), need, &e);
  snprintf(message, sizeof message, "kvfpga_open of counter8-esp32.kbit failed with code %d", int(e.code));
  TEST_ASSERT_NOT_NULL_MESSAGE(f, message);
  return f;
}

bool any_pin(uint8_t gpio, uint8_t mode) { return gpio != 6 && !(mode != kModeInput && gpio >= 34); }
bool not_gpio17(uint8_t gpio, uint8_t mode) { return gpio != 17 && any_pin(gpio, mode); }
bool no_pull_up(uint8_t gpio, uint8_t mode) { return mode != kModeInputPullUp && any_pin(gpio, mode); }

// Fake board pins: what the runner reads and every write it makes. A pad reads the level it drives, as on the ESP32.
// The counter and the blocks' designs have no pin with an enable: `drives` stays 0.
struct FakePins : FpgaPinIo {
  uint8_t level[40] = {};
  uint8_t written[40] = {};
  int writes[40] = {};
  int reads_of_others = 0;
  uint8_t read(uint8_t gpio) override {
    if (gpio != 0) reads_of_others++;
    return level[gpio];
  }
  void write(uint8_t gpio, uint8_t value) override {
    written[gpio] = level[gpio] = value;
    writes[gpio]++;
  }
  int drives = 0;
  void drive(uint8_t, bool) override { drives++; }
  // The counter's low nibble as the four output pins show it.
  unsigned nibble() const { return written[2] | written[4] << 1 | written[16] << 2 | written[17] << 3; }
};

// ---- The board's blocks (HW-E6): uart_probe-esp32.kbit ----

std::vector<uint32_t> probe_words;
uint32_t probe_bytes = 0;
std::vector<uint64_t> probe_arena, block_arena;

kvfpga* open_probe() {
  read_kbit("uart_probe-esp32.kbit", probe_words, probe_bytes);
  const uint8_t* bytes = reinterpret_cast<const uint8_t*>(probe_words.data());
  uint32_t need = 0;
  kvfpga_error e = {};
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, kvfpga_measure(bytes, probe_bytes, &need, &e), "kvfpga_measure of uart_probe-esp32.kbit");
  probe_arena.assign((need + 7) / 8, 0);
  kvfpga* f = kvfpga_open(bytes, probe_bytes, probe_arena.data(), need, &e);
  snprintf(message, sizeof message, "kvfpga_open of uart_probe-esp32.kbit failed with code %d", int(e.code));
  TEST_ASSERT_NOT_NULL_MESSAGE(f, message);
  return f;
}

// The port named `name` (its index), failing the test when the design has none.
uint32_t find_port(const kvfpga* f, const char* name, kvfpga_signal_info& info) {
  for (uint32_t i = 0; i < kvfpga_port_count(f); i++)
    if (kvfpga_port(f, i, &info) == KVFPGA_OK && info.name_len == strlen(name) && memcmp(info.name, name, info.name_len) == 0)
      return i;
  snprintf(message, sizeof message, "the design has no port %s", name);
  TEST_FAIL_MESSAGE(message);
  return 0;
}

uint32_t read_port(const kvfpga* f, const char* name) {
  kvfpga_signal_info info;
  find_port(f, name, info);
  uint32_t value = 0;
  kvfpga_read(f, info.vector, &value, 1);
  return value;
}

// A wire from the UART's tx to its rx (the map's loopback on GPIO4): what is sent comes back, in order.
struct Loop {
  std::vector<uint8_t> bytes;
  size_t sends = 0;
  static uint32_t send(void* u, uint32_t, const uint8_t* d, uint32_t n, const uint8_t*) {
    auto* l = static_cast<Loop*>(u);
    l->bytes.insert(l->bytes.end(), d, d + n);
    l->sends++;
    return 1;
  }
  static uint32_t receive(void* u, uint32_t, uint8_t* d, uint32_t cap, uint8_t*) {
    auto* l = static_cast<Loop*>(u);
    const uint32_t n = uint32_t(l->bytes.size() < cap ? l->bytes.size() : cap);
    memcpy(d, l->bytes.data(), n);
    l->bytes.erase(l->bytes.begin(), l->bytes.begin() + n);
    return n;
  }
  static uint32_t status(void*, uint32_t) { return 0; }
};

// ---- Ports with an enable (HW-E10): open_drain-esp32.kbit and tri_buffer-esp32.kbit ----

// A board .kbit of conformance/kvfpga/board, open in `arena` (its words in `words`).
kvfpga* open_board_kbit(const char* name, std::vector<uint32_t>& words, std::vector<uint64_t>& arena) {
  uint32_t bytes = 0;
  read_kbit(name, words, bytes);
  const uint8_t* image_bytes = reinterpret_cast<const uint8_t*>(words.data());
  uint32_t need = 0;
  kvfpga_error e = {};
  snprintf(message, sizeof message, "kvfpga_measure of %s", name);
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, kvfpga_measure(image_bytes, bytes, &need, &e), message);
  arena.assign((need + 7) / 8, 0);
  kvfpga* f = kvfpga_open(image_bytes, bytes, arena.data(), need, &e);
  snprintf(message, sizeof message, "kvfpga_open of %s failed with code %d", name, int(e.code));
  TEST_ASSERT_NOT_NULL_MESSAGE(f, message);
  return f;
}

std::vector<uint32_t> enable_words;
std::vector<uint64_t> enable_arena;

// Pads with a driver that turns on and off (a pin with an enable, D-HW38): a pad reads its own level while its driver
// is on, else what is outside (`outside`: its pull, a button, another device on the line). `log` has every write and
// drive in order, as "w13=0 d13=1".
struct BusPads : FpgaPinIo {
  uint8_t outside[40] = {};
  uint8_t level[40] = {};
  bool on[40] = {};
  std::string log;
  uint8_t read(uint8_t gpio) override { return on[gpio] ? level[gpio] : outside[gpio]; }
  void write(uint8_t gpio, uint8_t value) override {
    level[gpio] = value;
    log += "w" + std::to_string(gpio) + "=" + std::to_string(value) + " ";
  }
  void drive(uint8_t gpio, bool value) override {
    on[gpio] = value;
    log += "d" + std::to_string(gpio) + "=" + std::to_string(value ? 1 : 0) + " ";
  }
  // The log since the last call.
  std::string take() {
    std::string s = log;
    log.clear();
    return s;
  }
};

bool not_gpio13_output(uint8_t gpio, uint8_t mode) { return !(gpio == 13 && mode == kModeOutput) && any_pin(gpio, mode); }

bool not_gpio4_input(uint8_t gpio, uint8_t mode) { return !(gpio == 4 && mode == kModeInput) && any_pin(gpio, mode); }

void test_block_pins_are_planned_with_their_role() {
  kvfpga* f = open_probe();
  FpgaPin pins[kFpgaMaxPins];
  FpgaBlockPin block_pins[kFpgaMaxBlockPins];
  size_t count = 0, block_count = 0;
  FpgaProblemRecord p;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, plan_pins(f, any_pin, pins, count, p), "uart_probe's port pins (none)");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, plan_block_pins(f, any_pin, pins, count, block_pins, block_count, p),
                            "the UART's tx and rx on GPIO4 are its loopback, which passes");
  snprintf(message, sizeof message, "%u block pins: GPIO%u %s, GPIO%u %s; expected GPIO4 driven (tx), GPIO4 read (rx)",
           unsigned(block_count), block_pins[0].gpio, block_pins[0].input ? "read" : "driven", block_pins[1].gpio,
           block_pins[1].input ? "read" : "driven");
  TEST_ASSERT_TRUE_MESSAGE(block_count == 2 && block_pins[0].gpio == 4 && !block_pins[0].input && block_pins[1].gpio == 4 &&
                               block_pins[1].input && block_pins[0].block == 0 && block_pins[1].block == 0,
                           message);
  TEST_ASSERT_EQUAL_MESSAGE(kPinNotAllowed, plan_block_pins(f, not_gpio4_input, pins, count, block_pins, block_count, p),
                            "a board that cannot read GPIO4 refuses the UART's rx there");
  snprintf(message, sizeof message, "problem %u (block %lu, GPIO%lu); expected 16 (block 0, GPIO4)", p.problem,
           (unsigned long)p.expected, (unsigned long)p.got);
  TEST_ASSERT_TRUE_MESSAGE(p.problem == kProblemBlockPin && p.expected == 0 && p.got == 4, message);
  FpgaPin port_on_gpio4 = {4, kModeOutput, false, 0, 0, 0};
  TEST_ASSERT_EQUAL_MESSAGE(kPinNotAllowed, plan_block_pins(f, any_pin, &port_on_gpio4, 1, block_pins, block_count, p),
                            "a port's pin on GPIO4 leaves it to no block");
}

// pwm_probe-esp32.kbit: its PWM drives GPIO16, and its port `pad` reads GPIO16 back (enable on GPIO13).
void test_a_port_may_read_the_pad_its_block_drives_without_debounce() {
  std::vector<uint32_t> words;
  uint32_t bytes = 0;
  read_kbit("pwm_probe-esp32.kbit", words, bytes);
  uint32_t need = 0;
  kvfpga_error e = {};
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, kvfpga_measure(reinterpret_cast<const uint8_t*>(words.data()), bytes, &need, &e),
                            "kvfpga_measure of pwm_probe-esp32.kbit");
  std::vector<uint64_t> a((need + 7) / 8, 0);
  kvfpga* f = kvfpga_open(reinterpret_cast<const uint8_t*>(words.data()), bytes, a.data(), need, &e);
  TEST_ASSERT_NOT_NULL_MESSAGE(f, "kvfpga_open of pwm_probe-esp32.kbit");
  FpgaPin pins[kFpgaMaxPins];
  FpgaBlockPin block_pins[kFpgaMaxBlockPins];
  size_t count = 0, block_count = 0;
  FpgaProblemRecord p;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, plan_pins(f, any_pin, pins, count, p), "pwm_probe's port pins");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, plan_block_pins(f, any_pin, pins, count, block_pins, block_count, p),
                            "an input port on the PWM's own pad passes");
  bool pad_raw = false, enable_raw = true;
  for (size_t i = 0; i < count; i++) {
    if (pins[i].gpio == 16) pad_raw = pins[i].raw;
    if (pins[i].gpio == 13) enable_raw = pins[i].raw;
  }
  snprintf(message, sizeof message, "GPIO16 (pad) raw %d, GPIO13 (enable) raw %d; expected 1 and 0: only the block's pad "
           "skips the debounce", int(pad_raw), int(enable_raw));
  TEST_ASSERT_TRUE_MESSAGE(pad_raw && !enable_raw && block_count == 1 && block_pins[0].gpio == 16 && !block_pins[0].input,
                           message);
}

void test_a_design_with_blocks_needs_a_clock() {
  kvfpga* f = open_probe();
  FpgaRun run;
  run.mode = kFpgaFree;
  run.clock_port = kFpgaNoClock;
  FpgaProblemRecord p;
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, check_run(run, f, 1, 1000000, p), "free mode with a block is refused");
  snprintf(message, sizeof message, "problem %u (%lu blocks); expected 15 (1 block)", p.problem, (unsigned long)p.expected);
  TEST_ASSERT_TRUE_MESSAGE(p.problem == kProblemBlocksNeedClock && p.expected == 1, message);
  kvfpga* counter = open_counter();
  TEST_ASSERT_EQUAL_MESSAGE(kOk, check_run(run, counter, 1, 1000000, p), "free mode without blocks still runs");
}

void test_runner_runs_the_blocks_edge_by_edge() {
  kvfpga* f = open_probe();
  const uint32_t need = kvfpga_blocks_measure(f);
  block_arena.assign((need + 7) / 8, 0);
  Loop loop;
  const kvfpga_block_io io_blocks = {&loop, Loop::send, Loop::receive, Loop::status, nullptr};
  FpgaRunner r;
  r.set_blocks(block_arena.data(), need, &io_blocks);
  FakePins io;
  FpgaRun run;
  run.mode = kFpgaFastest;
  kvfpga_signal_info clk;
  run.clock_port = uint8_t(find_port(f, "clk", clk));
  kvfpga_error e = {};
  // Twice: the second run starts from power-up again, the blocks too (their tx_ready 1, nothing queued).
  for (int pass = 0; pass < 2; pass++) {
    loop.bytes.clear();
    snprintf(message, sizeof message, "run %d starts (core error %d)", pass + 1, int(e.code));
    TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.start(f, nullptr, 0, run, io, 0, 0, &e), message);
    uint32_t t = 0;
    for (int cycle = 0; cycle < 3000 && read_port(f, "good") + read_port(f, "bad") < 1000; cycle++) {
      TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(true, io, t += 10, &e), "a rising edge with the blocks");
      TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(false, io, t += 10, &e), "a falling edge");
    }
    snprintf(message, sizeof message, "run %d after %u cycles: sent %u, good %u, bad %u; expected 1000, 1000, 0", pass + 1,
             unsigned(r.cycles()), read_port(f, "sent"), read_port(f, "good"), read_port(f, "bad"));
    TEST_ASSERT_TRUE_MESSAGE(read_port(f, "sent") == 1000 && read_port(f, "good") == 1000 && read_port(f, "bad") == 0, message);
  }
  TEST_ASSERT_EQUAL_MESSAGE(0, io.reads_of_others, "a design whose only pins are its block's never reads a pad itself");
}

// ---- Recording (HW-E7, kvfpga_record.h) ----

// Every port of `f`, to compare a run with its replay.
std::vector<uint32_t> all_ports(const kvfpga* f) {
  std::vector<uint32_t> values;
  for (uint32_t i = 0; i < kvfpga_port_count(f); i++) {
    kvfpga_signal_info s;
    kvfpga_port(f, i, &s);
    std::vector<uint32_t> w((s.width + 31) / 32);
    kvfpga_read(f, s.vector, w.data(), uint32_t(w.size()));
    values.insert(values.end(), w.begin(), w.end());
  }
  return values;
}

// The stream of `r`'s recording, read in chunks as FPGA_RECORD_READ reads it.
void drain(FpgaRunner& r, std::vector<uint8_t>& stream) {
  uint8_t chunk[237];
  uint32_t n = 0;
  kvfpga_error e = {};
  while (kvfpga_recorder_read(r.recorder(), stream.size(), chunk, sizeof chunk, &n, &e) == KVFPGA_OK && n)
    stream.insert(stream.end(), chunk, chunk + n);
}

// The run recorded, ended and drained: replayed on the same design (kvfpga_replay resets it), it ends with every port
// as the run left it.
void replays_the_same(kvfpga* f, FpgaRunner& r, std::vector<uint8_t>& stream, uint32_t kbit_crc, uint64_t cycles,
                      const char* what) {
  r.end_recording();
  drain(r, stream);
  const std::vector<uint32_t> after_run = all_ports(f);
  std::vector<uint64_t> replay_arena(kvfpga_replay_measure(f) / 8 + 1);
  kvfpga_replay_report report = {};
  kvfpga_error e = {};
  const int32_t s = kvfpga_replay(f, replay_arena.data(), uint32_t(replay_arena.size() * 8), kbit_crc, stream.data(),
                                  uint32_t(stream.size()), nullptr, nullptr, &report, &e);
  char text[300];
  kvfpga_describe(&e, text, sizeof text);
  snprintf(message, sizeof message, "%s: the replay of %u bytes gives %d (%s), end %u after %u cycles of %u",
           what, unsigned(stream.size()), int(s), text, unsigned(report.end), unsigned(report.cycles), unsigned(cycles));
  TEST_ASSERT_TRUE_MESSAGE(s == KVFPGA_OK && report.end == KVFPGA_REPLAY_ENDED && report.cycles == cycles, message);
  snprintf(message, sizeof message, "%s: every port after the replay as after the run", what);
  TEST_ASSERT_TRUE_MESSAGE(all_ports(f) == after_run, message);
}

void test_runner_records_a_run_with_blocks_that_replays_the_same() {
  kvfpga* f = open_probe();
  const uint32_t need = kvfpga_blocks_measure(f);
  block_arena.assign((need + 7) / 8, 0);
  Loop loop;
  const kvfpga_block_io io_blocks = {&loop, Loop::send, Loop::receive, Loop::status, nullptr};
  FpgaRunner r;
  r.set_blocks(block_arena.data(), need, &io_blocks);
  FpgaRun run;
  run.mode = kFpgaFastest;
  kvfpga_signal_info clk;
  run.clock_port = uint8_t(find_port(f, "clk", clk));
  const uint32_t crc = kvfpga_crc32(reinterpret_cast<const uint8_t*>(probe_words.data()), probe_bytes);
  kvfpga_record_info info = {crc, run.clock_port, 64, 0, {}};
  std::vector<uint64_t> record_arena(kvfpga_recorder_measure(f, 4096) / 8 + 1);
  r.set_recording(record_arena.data(), uint32_t(record_arena.size() * 8), 4096, &info);
  FakePins io;
  kvfpga_error e = {};
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.start(f, nullptr, 0, run, io, 0, 0, &e), "the run starts, recording");
  std::vector<uint8_t> stream;
  uint32_t t = 0;
  while (read_port(f, "good") < 200) {
    TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(true, io, t += 10, &e), "a rising edge");
    TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(false, io, t += 10, &e), "a falling edge");
    drain(r, stream);  // as the PC reads it while the run goes on
  }
  replays_the_same(f, r, stream, crc, r.cycles(), "uart_probe");
}

void test_runner_records_pins_and_a_reset_between_edges() {
  load_kbit();
  kvfpga* f = open_counter();
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  plan_pins(f, any_pin, pins, count, p);
  FakePins io;
  io.level[0] = 1;
  FpgaRun run;
  run.mode = kFpgaTimer;
  run.clock_port = 0;
  FpgaRunner r;
  const uint32_t crc = kvfpga_crc32(image(), image_bytes);
  kvfpga_record_info info = {crc, 0, 16, 0, {}};
  std::vector<uint64_t> record_arena(kvfpga_recorder_measure(f, 1024) / 8 + 1);
  r.set_recording(record_arena.data(), uint32_t(record_arena.size() * 8), 1024, &info);
  kvfpga_error e = {};
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.start(f, pins, count, run, io, 0, 0, &e), "the run starts, recording");
  std::vector<uint8_t> stream;
  uint32_t t = 0;
  for (int cycle = 0; cycle < 40; cycle++) {
    if (cycle == 10 || cycle == 13) {
      io.level[0] = cycle == 10 ? 0 : 1;  // BOOT pressed, then released: n_rst between edges
      TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.poll(io, t += 10, &e), "a poll with BOOT changed");
    }
    TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(true, io, t += 10, &e), "a rising edge");
    TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(false, io, t += 10, &e), "a falling edge");
    TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.poll(io, t += 10, &e), "a poll with nothing new (not recorded)");
  }
  snprintf(message, sizeof message, "the counter shows %u; expected 27 (40 cycles, held in reset for 3 of them, 10 from "
           "the release)", io.nibble());
  TEST_ASSERT_EQUAL_MESSAGE(27u & 15u, io.nibble(), message);
  replays_the_same(f, r, stream, crc, 40, "counter8 with BOOT");
}

// FPGA_RECORD_REPLY's body as frames.txt has it: none when the run did not record, and the first record of a board's
// recording (the counter's .kbit taken as CRC32 0xDEADBEEF, the timer at 2 Hz, a check every 1024 cycles, firmware 0.7.0).
void test_record_reply_bodies_are_the_vectors() {
  uint8_t body[kMaxBody];
  size_t n = 0;
  kvfpga_error e = {};
  const conformance::Vector& none = conformance::find("fpga_record_reply_none");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, record_reply(nullptr, 0, body, n, &e), "no recording: answered");
  TEST_ASSERT_EQUAL_MESSAGE(none.payload_len - 2, n, "fpga_record_reply_none: its length");
  TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(none.payload + 2, body, n, "fpga_record_reply_none: no recording");

  load_kbit();
  kvfpga* f = open_counter();
  const FpgaRun run = FpgaRun::read(conformance::find("fpga_run_timer_2hz_port0").payload + 2);
  const kvfpga_record_info info = board_record_info(0xDEADBEEF, run, 1024, 0, 7, 0);
  std::vector<uint64_t> record_arena(kvfpga_recorder_measure(f, 1024) / 8 + 1);
  kvfpga_recorder* r = kvfpga_recorder_open(f, record_arena.data(), uint32_t(record_arena.size() * 8), 1024, &info, &e);
  TEST_ASSERT_NOT_NULL_MESSAGE(r, "the recorder opens on counter8");
  const conformance::Vector& first = conformance::find("fpga_record_reply_first_record");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, record_reply(r, 0, body, n, &e), "the first read, from byte 0");
  TEST_ASSERT_EQUAL_MESSAGE(first.payload_len - 2, n, "fpga_record_reply_first_record: its length");
  TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(first.payload + 2, body, n, "fpga_record_reply_first_record: the first record");
  // A reply the PC lost: read again from byte 0, the same bytes come; past what was written, refused with its range.
  uint8_t again[kMaxBody];
  size_t m = 0;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, record_reply(r, 0, again, m, &e), "a second read from byte 0");
  TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(body, again, n, "a read again from the same byte gives the same reply");
  TEST_ASSERT_EQUAL_MESSAGE(n, m, "and the same length");
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, record_reply(r, 1000, again, m, &e), "a read past what was written is refused");
  char why[200];
  kvfpga_describe(&e, why, sizeof why);
  TEST_ASSERT_NOT_NULL_MESSAGE(strstr(why, "read from byte 1000"), why);
  const FpgaRun recorded = FpgaRun::read(conformance::find("fpga_run_recorded_timer_2hz").payload + 2);
  TEST_ASSERT_EQUAL_MESSAGE(kFpgaRunRecordBody, conformance::find("fpga_run_recorded_timer_2hz").payload_len - 2,
                            "fpga_run_recorded_timer_2hz: FPGA_RUN's 10 bytes and «record»");
  TEST_ASSERT_EQUAL_MESSAGE(2000u, recorded.milli_hz, "its run is the timer at 2 Hz");
}

// ---- Load in chunks ----

void test_load_in_order_then_crc() {
  FpgaLoader load;
  FpgaProblemRecord p;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, load.begin(352, 0xCAFE, 1000, p), "a 352-byte load into 1000 bytes of flash is accepted");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, load.chunk(0, 246, p), "the first chunk at offset 0");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, load.chunk(246, 106, p), "the last chunk ends at the size");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, load.end(p), "every byte came");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, load.check_crc(0xCAFE, p), "the CRC read back is the one announced");
  TEST_ASSERT_EQUAL_MESSAGE(kBitstreamBad, load.check_crc(0xBEEF, p), "another CRC is refused");
  snprintf(message, sizeof message, "problem %u expected 0x%x got 0x%x; expected 4 (CRC) with 0xcafe and 0xbeef", p.problem,
           unsigned(p.expected), unsigned(p.got));
  TEST_ASSERT_TRUE_MESSAGE(p.problem == kProblemCrc && p.expected == 0xCAFE && p.got == 0xBEEF, message);
}

void test_load_refusals_say_their_problem() {
  struct Case {
    const char* what;
    AckStatus status;
    uint8_t problem;
    uint32_t expected, got;
  };
  FpgaLoader load;
  FpgaProblemRecord p;
  auto check = [&](const Case& c, AckStatus got) {
    snprintf(message, sizeof message, "%s: status %u problem %u expected %u got %u; expected status %u problem %u (%u, %u)",
             c.what, got, p.problem, unsigned(p.expected), unsigned(p.got), c.status, c.problem, unsigned(c.expected),
             unsigned(c.got));
    TEST_ASSERT_TRUE_MESSAGE(got == c.status && p.problem == c.problem && p.expected == c.expected && p.got == c.got, message);
  };
  check({"a chunk with no load begun", kBitstreamBad, kProblemNoLoad, 0, 0}, load.chunk(0, 10, p));
  check({"the end with no load begun", kBitstreamBad, kProblemNoLoad, 0, 0}, load.end(p));
  check({"more than the flash holds", kBitstreamTooBig, kProblemFlashFull, 1000, 1001}, load.begin(1001, 0, 1000, p));
  load.begin(100, 0, 1000, p);
  check({"a chunk out of order", kBitstreamBad, kProblemChunkOrder, 0, 10}, load.chunk(10, 10, p));
  TEST_ASSERT_FALSE_MESSAGE(load.active(), "a chunk out of order ends the load");
  load.begin(100, 0, 1000, p);
  load.chunk(0, 90, p);
  check({"a chunk past the size", kBitstreamBad, kProblemChunkOrder, 90, 101}, load.chunk(90, 11, p));
  load.begin(100, 0, 1000, p);
  load.chunk(0, 90, p);
  check({"the end before the last byte", kBitstreamBad, kProblemIncomplete, 100, 90}, load.end(p));

  AckStatus s = load.begin(10, 0, 1000, p);
  snprintf(message, sizeof message, "a 10-byte load: status %u problem %u core code %d expected %u got %u; expected %u, 5, "
           "KVFPGA_E_SHORT, %u, 10", s, p.problem, int(p.core.code), unsigned(p.core.expected), unsigned(p.core.got),
           kBitstreamBad, KVFPGA_HEADER_BYTES);
  TEST_ASSERT_TRUE_MESSAGE(s == kBitstreamBad && p.problem == kProblemCore && p.core.code == KVFPGA_E_SHORT &&
                               p.core.expected == KVFPGA_HEADER_BYTES && p.core.got == 10, message);
}

// ---- FPGA_RUN ----

void test_run_round_trips_the_vector() {
  const conformance::Vector& v = conformance::find("fpga_run_timer_2hz_port0");
  FpgaRun r = FpgaRun::read(v.payload + 2);
  uint8_t back[kFpgaRunBody];
  r.write(back);
  snprintf(message, sizeof message, "fpga_run_timer_2hz_port0: mode %u clock %u milli_hz %u cycles %u; expected 0, 0, 2000, 0",
           r.mode, r.clock_port, unsigned(r.milli_hz), unsigned(r.cycles));
  TEST_ASSERT_TRUE_MESSAGE(r.mode == kFpgaTimer && r.clock_port == 0 && r.milli_hz == 2000 && r.cycles == 0, message);
  TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(v.payload + 2, back, kFpgaRunBody, "FpgaRun::write gives the vector's bytes back");
}

FpgaRun run_of(uint8_t mode, uint8_t clock, uint32_t milli_hz, uint32_t cycles) {
  FpgaRun r;
  r.mode = mode;
  r.clock_port = clock;
  r.milli_hz = milli_hz;
  r.cycles = cycles;
  return r;
}

void test_run_checks_the_clock_and_the_rate() {
  kvfpga* f = open_counter();  // ports: 0 clk (in, 1 bit), 1 n_rst (in), 2 cout (out, 8 bits)
  FpgaProblemRecord p;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, check_run(run_of(kFpgaTimer, 0, 2000, 0), f, 1, 1000000000, p), "clk at 2 Hz");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, check_run(run_of(kFpgaFastest, 0, 0, 10000), f, 1, 1000000000, p), "clk as fast as it goes");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, check_run(run_of(kFpgaFree, kFpgaNoClock, 0, 0), f, 1, 1000000000, p), "free, no clock");
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, check_run(run_of(kFpgaFree, 0, 0, 0), f, 1, 1000000000, p),
                            "free mode names no clock port");
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, check_run(run_of(3, 0, 0, 0), f, 1, 1000000000, p), "mode 3 does not exist");
  TEST_ASSERT_EQUAL_MESSAGE(kBadFrequency, check_run(run_of(kFpgaTimer, 0, 0, 0), f, 1, 1000000000, p),
                            "a timer at 0 Hz is past the board's range");
  p = FpgaProblemRecord{};
  AckStatus s = check_run(run_of(kFpgaTimer, 2, 2000, 0), f, 1, 1000000000, p);
  snprintf(message, sizeof message, "cout as the clock: status %u problem %u expected %u got %u; expected %u, 11, 3 ports, 2",
           s, p.problem, unsigned(p.expected), unsigned(p.got), kBadArgument);
  TEST_ASSERT_TRUE_MESSAGE(s == kBadArgument && p.problem == kProblemClockPort && p.expected == 3 && p.got == 2, message);
}

// ---- Pins ----

void test_pins_come_from_the_kbit() {
  kvfpga* f = open_counter();
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, plan_pins(f, any_pin, pins, count, p), "the counter's five pins are allowed");
  const uint8_t gpios[] = {2, 4, 16, 17, 0};
  for (size_t i = 0; i < 5 && i < count; i++) {
    const FpgaPin& pin = pins[i];
    const bool input = i == 4;
    const uint8_t mode = input ? uint8_t(kModeInputPullUp) : uint8_t(kModeOutput);
    snprintf(message, sizeof message, "pin %u: GPIO%u mode %u active_low %d port %u bit %u; expected GPIO%u, mode %u, "
             "active high, port %u, bit %u", unsigned(i), pin.gpio, pin.mode, pin.active_low, unsigned(pin.port),
             unsigned(pin.bit), gpios[i], mode, input ? 1u : 2u, input ? 0u : unsigned(i));
    TEST_ASSERT_TRUE_MESSAGE(pin.gpio == gpios[i] && pin.mode == mode && !pin.active_low && pin.port == (input ? 1u : 2u) &&
                                 pin.bit == (input ? 0u : i), message);
  }
  TEST_ASSERT_EQUAL_MESSAGE(5, count, "the .kbit has five pins");

  AckStatus s = plan_pins(f, not_gpio17, pins, count, p);
  snprintf(message, sizeof message, "GPIO17 not allowed: status %u problem %u expected %u got %u; expected %u, 10, pin 3, GPIO17",
           s, p.problem, unsigned(p.expected), unsigned(p.got), kPinNotAllowed);
  TEST_ASSERT_TRUE_MESSAGE(s == kPinNotAllowed && p.problem == kProblemPinNotAllowed && p.expected == 3 && p.got == 17, message);
  s = plan_pins(f, no_pull_up, pins, count, p);
  snprintf(message, sizeof message, "a board without pull-ups: status %u problem %u expected %u got %u; expected %u, 10, pin 4 "
           "(BOOT with its pull-up), GPIO0", s, p.problem, unsigned(p.expected), unsigned(p.got), kPinNotAllowed);
  TEST_ASSERT_TRUE_MESSAGE(s == kPinNotAllowed && p.problem == kProblemPinNotAllowed && p.expected == 4 && p.got == 0, message);
}

// ---- The runner ----

void test_runner_counts_on_the_pins_and_touches_only_its_own() {
  kvfpga* f = open_counter();
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  plan_pins(f, any_pin, pins, count, p);
  FakePins io;
  io.level[0] = 1;  // BOOT released: the pull-up holds it high, so n_rst = 1
  FpgaRun run;
  run.mode = kFpgaFastest;
  run.clock_port = 0;
  run.cycles = 5;
  FpgaRunner r;
  kvfpga_error e = {};
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.start(f, pins, count, run, io, 0, 0, &e), "the runner starts");
  snprintf(message, sizeof message, "after start: outputs %x, writes GPIO2 %d GPIO4 %d; expected 0 written once each",
           io.nibble(), io.writes[2], io.writes[4]);
  TEST_ASSERT_TRUE_MESSAGE(io.nibble() == 0 && io.writes[2] == 1 && io.writes[4] == 1, message);
  uint32_t t = 0;
  while (!r.done()) {
    TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(true, io, t += 10, &e), "a rising edge");
    TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(false, io, t += 10, &e), "a falling edge");
    TEST_ASSERT_TRUE_MESSAGE(r.cycles() <= 5, "done() stops the run after its five cycles");
  }
  snprintf(message, sizeof message, "after %u cycles the pins show %u; expected 5 (LED and GPIO16 on); GPIO2 written %d "
           "times, expected 6 (once at the start and at each of the 5 changes of bit 0)", unsigned(r.cycles()),
           io.nibble(), io.writes[2]);
  TEST_ASSERT_TRUE_MESSAGE(r.cycles() == 5 && io.nibble() == 5 && io.writes[2] == 6 && io.writes[17] == 1, message);
  snprintf(message, sizeof message, "the runner read %d times a pin that is not BOOT; it reads only its input pins",
           io.reads_of_others);
  TEST_ASSERT_EQUAL_MESSAGE(0, io.reads_of_others, message);
  for (int gpio = 0; gpio < 40; gpio++) {
    const bool own = gpio == 2 || gpio == 4 || gpio == 16 || gpio == 17;
    snprintf(message, sizeof message, "GPIO%d was written %d times; only the .kbit's outputs (2, 4, 16, 17) are touched",
             gpio, io.writes[gpio]);
    TEST_ASSERT_TRUE_MESSAGE(own || io.writes[gpio] == 0, message);
  }

  io.level[0] = 0;  // BOOT pressed: n_rst = 0, the counter's asynchronous reset, between two edges
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.poll(io, t += 10, &e), "a poll with BOOT pressed");
  snprintf(message, sizeof message, "BOOT pressed between edges: the pins show %u and %u cycles; expected 0 (the asynchronous "
           "reset acts without an edge) and still 5", io.nibble(), unsigned(r.cycles()));
  TEST_ASSERT_TRUE_MESSAGE(io.nibble() == 0 && r.cycles() == 5, message);
}

void test_free_mode_follows_the_inputs() {
  kvfpga* f = open_counter();
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  plan_pins(f, any_pin, pins, count, p);
  FakePins io;
  io.level[0] = 0;  // in reset
  FpgaRun run;
  run.mode = kFpgaFree;
  run.clock_port = kFpgaNoClock;
  FpgaRunner r;
  kvfpga_error e = {};
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.start(f, pins, count, run, io, 0, 0, &e), "the free run starts");
  for (int i = 0; i < 3; i++) r.poll(io, 0, &e);
  io.level[0] = 1;
  for (int i = 0; i < 3; i++) r.poll(io, 0, &e);
  snprintf(message, sizeof message, "free mode: %u cycles after one change of BOOT in six polls; expected 1, and the pins at 0 "
           "(no clock: the counter holds), got %u", unsigned(r.cycles()), io.nibble());
  TEST_ASSERT_TRUE_MESSAGE(r.cycles() == 1 && io.nibble() == 0, message);
}

void test_runner_debounces_inputs_when_asked() {
  kvfpga* f = open_counter();
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  plan_pins(f, any_pin, pins, count, p);
  FakePins io;
  io.level[0] = 1;
  FpgaRun run;
  run.mode = kFpgaFastest;
  run.clock_port = 0;
  FpgaRunner r;
  kvfpga_error e = {};
  r.start(f, pins, count, run, io, 0, 5000, &e);
  r.edge(true, io, 100, &e);
  r.edge(false, io, 200, &e);
  io.level[0] = 0;  // a 1 ms glitch on BOOT: shorter than the 5 ms debounce
  r.edge(true, io, 300, &e);
  r.edge(false, io, 1300, &e);
  io.level[0] = 1;
  r.edge(true, io, 1400, &e);
  snprintf(message, sizeof message, "with a 5 ms debounce a 1 ms glitch on BOOT gave %u; expected 3 (no reset)", io.nibble());
  TEST_ASSERT_EQUAL_MESSAGE(3, io.nibble(), message);
}

// ---- Pins with an enable (HW-E10) ----

void test_pins_with_an_enable_are_planned_as_inputs_that_also_drive() {
  kvfpga* f = open_board_kbit("open_drain-esp32.kbit", enable_words, enable_arena);
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, plan_pins(f, any_pin, pins, count, p), "open_drain's three pins are allowed");
  kvfpga_signal_info info;
  const uint32_t sda = find_port(f, "sda", info);
  const FpgaPin* pin = nullptr;
  for (size_t i = 0; i < count; i++)
    if (pins[i].gpio == 13) pin = &pins[i];
  TEST_ASSERT_NOT_NULL_MESSAGE(pin, "open_drain's sda is on GPIO13");
  snprintf(message, sizeof message, "sda's pin: port %u mode %u enabled %u raw %d writes %d reads %d; expected port %u, "
           "mode %u (an input with its pull-up while released), enabled %u (inout), raw (a line, no debounce), and it "
           "both writes and reads", unsigned(pin->port), pin->mode, pin->enabled, pin->raw, pin->writes(), pin->reads(),
           unsigned(sda), kModeInputPullUp, KVFPGA_DIR_INOUT);
  TEST_ASSERT_TRUE_MESSAGE(pin->port == sda && pin->mode == kModeInputPullUp && pin->enabled == KVFPGA_DIR_INOUT && pin->raw &&
                               pin->writes() && pin->reads() && !pin->output(), message);

  const AckStatus s = plan_pins(f, not_gpio13_output, pins, count, p);
  snprintf(message, sizeof message, "GPIO13 cannot drive: status %u problem %u got GPIO%u; expected %u, problem 10, GPIO13 "
           "(an inout's pin drives too)", s, p.problem, unsigned(p.got), kPinNotAllowed);
  TEST_ASSERT_TRUE_MESSAGE(s == kPinNotAllowed && p.problem == kProblemPinNotAllowed && p.got == 13, message);

  kvfpga* t = open_board_kbit("tri_buffer-esp32.kbit", enable_words, enable_arena);
  TEST_ASSERT_EQUAL_MESSAGE(kOk, plan_pins(t, any_pin, pins, count, p), "tri_buffer's three pins are allowed");
  pin = nullptr;
  for (size_t i = 0; i < count; i++)
    if (pins[i].gpio == 13) pin = &pins[i];
  TEST_ASSERT_NOT_NULL_MESSAGE(pin, "tri_buffer's y is on GPIO13");
  snprintf(message, sizeof message, "y's pin: mode %u enabled %u writes %d reads %d; expected mode %u (its pull-down while "
           "released), enabled %u (tri-state), writes and does not read", pin->mode, pin->enabled, pin->writes(),
           pin->reads(), kModeInputPullDown, KVFPGA_DIR_TRISTATE);
  TEST_ASSERT_TRUE_MESSAGE(pin->mode == kModeInputPullDown && pin->enabled == KVFPGA_DIR_TRISTATE && pin->writes() &&
                               !pin->reads(), message);
}

void test_a_tri_state_pin_gets_its_level_before_its_driver_and_is_released_before_a_new_level() {
  kvfpga* f = open_board_kbit("tri_buffer-esp32.kbit", enable_words, enable_arena);
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  plan_pins(f, any_pin, pins, count, p);
  BusPads io;  // a = GPIO4, oe = GPIO16, y = GPIO13; all low
  FpgaRun run;
  run.mode = kFpgaFree;
  run.clock_port = kFpgaNoClock;
  FpgaRunner r;
  kvfpga_error e = {};
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.start(f, pins, count, run, io, 0, 0, &e), "the free run starts");
  std::string got = io.take();
  snprintf(message, sizeof message, "start with oe = 0: '%s'; expected 'd13=0 w13=0 ' (released, then its register)", got.c_str());
  TEST_ASSERT_TRUE_MESSAGE(got == "d13=0 w13=0 ", message);

  io.outside[4] = io.outside[16] = 1;  // a = 1, oe = 1
  r.poll(io, 10, &e);
  got = io.take();
  snprintf(message, sizeof message, "a = 1, oe = 1: '%s'; expected 'w13=1 d13=1 ' (the level, then the driver: no glitch)", got.c_str());
  TEST_ASSERT_TRUE_MESSAGE(got == "w13=1 d13=1 " && io.read(13) == 1, message);

  io.outside[4] = io.outside[16] = 0;  // a = 0 and oe = 0 at once
  r.poll(io, 20, &e);
  got = io.take();
  snprintf(message, sizeof message, "a = 0 and oe = 0 at once: '%s'; expected 'd13=0 w13=0 ' (released before the new "
           "level, which would show for an instant otherwise), and the pad reads its pull-down (0)", got.c_str());
  TEST_ASSERT_TRUE_MESSAGE(got == "d13=0 w13=0 " && io.read(13) == 0, message);
  TEST_ASSERT_EQUAL_MESSAGE(2, r.cycles(), "free mode: one cycle per change of the inputs");
}

void test_an_inout_reads_outside_while_released_and_its_own_data_while_driven() {
  kvfpga* f = open_board_kbit("open_drain-esp32.kbit", enable_words, enable_arena);
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  plan_pins(f, any_pin, pins, count, p);
  kvfpga_signal_info info;
  const uint32_t clk = find_port(f, "clk", info);
  BusPads io;
  io.outside[0] = 1;   // BOOT released (its pull-up): pull_low = 0
  io.outside[13] = 1;  // sda's pull-up
  FpgaRun run;
  run.mode = kFpgaFastest;
  run.clock_port = uint8_t(clk);
  FpgaRunner r;
  kvfpga_error e = {};
  TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.start(f, pins, count, run, io, 0, 0, &e), "the run starts");
  uint32_t t = 0;
  auto cycle = [&](int n) {
    for (int i = 0; i < n; i++) {
      TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(true, io, t += 10, &e), "a rising edge");
      TEST_ASSERT_EQUAL_MESSAGE(KVFPGA_OK, r.edge(false, io, t += 10, &e), "a falling edge");
    }
  };
  cycle(2);
  snprintf(message, sizeof message, "released: sda's driver %d, level (LED) %u, held %u, sda's outside value %u; expected "
           "off, 1 (the pull-up read back), 0, 1", io.on[13], io.level[2], read_port(f, "held"), read_port(f, "sda"));
  TEST_ASSERT_TRUE_MESSAGE(!io.on[13] && io.level[2] == 1 && read_port(f, "held") == 0 && read_port(f, "sda") == 1, message);

  io.outside[0] = 0;  // BOOT pressed: pull_low = 1, the design pulls sda low
  io.take();
  cycle(3);
  std::string got = io.take();
  snprintf(message, sizeof message, "pulled low: sda's driver %d and pad %u, level %u, held %u, sda's outside value %u, "
           "writes '%s'; expected on and 0 (its register got 0 before the driver), 0, more than 0, still 1 (driven, the pad "
           "is not read as outside)", io.on[13], io.read(13), io.level[2], read_port(f, "held"), read_port(f, "sda"), got.c_str());
  TEST_ASSERT_TRUE_MESSAGE(io.on[13] && io.read(13) == 0 && io.level[2] == 0 && read_port(f, "held") > 0 &&
                               read_port(f, "sda") == 1 && got.find("d13=1") != std::string::npos &&
                               (got.find("w13=0") == std::string::npos || got.find("w13=0") < got.find("d13=1")), message);

  io.outside[0] = 1;   // BOOT released: sda released again
  io.outside[13] = 0;  // and another device on the line holds it low
  cycle(1);
  const uint32_t held = read_port(f, "held");
  cycle(2);
  snprintf(message, sizeof message, "released while another device pulls low: driver %d, outside value %u, level %u, held "
           "%u → %u; expected off, 0 (read from the pad), 0, and held counting on (sda = 0)", io.on[13], read_port(f, "sda"),
           io.level[2], unsigned(held), read_port(f, "held"));
  TEST_ASSERT_TRUE_MESSAGE(!io.on[13] && read_port(f, "sda") == 0 && io.level[2] == 0 && read_port(f, "held") > held, message);
}

// ---- Watches and status ----

void test_watch_reply_reads_the_signals() {
  kvfpga* f = open_counter();
  FpgaPin pins[kFpgaMaxPins];
  size_t count = 0;
  FpgaProblemRecord p;
  plan_pins(f, any_pin, pins, count, p);
  FakePins io;
  io.level[0] = 1;
  FpgaRun run;
  run.mode = kFpgaFastest;
  run.clock_port = 0;
  FpgaRunner r;
  kvfpga_error e = {};
  r.start(f, pins, count, run, io, 0, 0, &e);
  for (int i = 0; i < 41; i++) r.edge(true, io, 0, &e), r.edge(false, io, 0, &e);

  const uint8_t request[] = {2, 2, 0, 1, 0};  // cout, n_rst
  uint8_t out[kMaxBody];
  size_t length = 0;
  AckStatus s = watch_reply(f, r.cycles(), pins, count, io, request, sizeof request, out, length, p);
  const uint8_t expected[] = {41, 0, 0, 0, 0, 0, 0, 0, 2, 2, 0, 1, 41, 0, 0, 0, 1, 0, 1, 1, 0, 0, 0};
  snprintf(message, sizeof message, "watch of cout and n_rst after 41 cycles: status %u, %u bytes; expected kOk and 23", s,
           unsigned(length));
  TEST_ASSERT_TRUE_MESSAGE(s == kOk && length == sizeof expected, message);
  TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(expected, out, sizeof expected,
                                       "cycles 41, two signals: cout (1 word) = 41, n_rst (1 word) = 1");

  // Signals 3–7: the pads of the .kbit's five pins (3 ports, 0 watches). The LED's pad (GPIO2) follows cout[0] = 1;
  // BOOT's (GPIO0) is the pin's raw level, 1 (released), whatever the polarity.
  const uint8_t pads[] = {2, 3, 0, 7, 0};
  s = watch_reply(f, r.cycles(), pins, count, io, pads, sizeof pads, out, length, p);
  const uint8_t expected_pads[] = {41, 0, 0, 0, 0, 0, 0, 0, 2, 3, 0, 1, 1, 0, 0, 0, 7, 0, 1, 1, 0, 0, 0};
  snprintf(message, sizeof message, "watch of the LED's and BOOT's pads: status %u, %u bytes; expected kOk and 23", s,
           unsigned(length));
  TEST_ASSERT_TRUE_MESSAGE(s == kOk && length == sizeof expected_pads, message);
  TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(expected_pads, out, sizeof expected_pads,
                                       "signal 3 = GPIO2's pad (cout[0] of 41 = 1), signal 7 = GPIO0's pad (1, released)");

  const uint8_t past[] = {1, 8, 0};
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, watch_reply(f, 0, pins, count, io, past, sizeof past, out, length, p),
                            "signal 8 is past the 3 ports, 0 watches and 5 pins");
  const uint8_t short_request[] = {2, 0, 0};
  TEST_ASSERT_EQUAL_MESSAGE(kBadLength, watch_reply(f, 0, pins, count, io, short_request, sizeof short_request, out, length, p),
                            "n = 2 with one signal is the wrong length");
  uint8_t many[1 + 2 * 35] = {35};
  p = FpgaProblemRecord{};
  s = watch_reply(f, 0, pins, count, io, many, sizeof many, out, length, p);
  snprintf(message, sizeof message, "35 one-word signals: status %u problem %u expected %u got %u; expected %u, 13, 250, 254",
           s, p.problem, unsigned(p.expected), unsigned(p.got), kBadArgument);
  TEST_ASSERT_TRUE_MESSAGE(s == kBadArgument && p.problem == kProblemWatchTooLong && p.expected == 250 && p.got == 254, message);
}

void check_status(const char* vector, const FpgaStatusInfo& s) {
  const conformance::Vector& v = conformance::find(vector);
  uint8_t body[kFpgaStatusBody];
  write_status(s, body);
  snprintf(message, sizeof message, "%s: %u body bytes; expected %u", vector, unsigned(v.payload_len - 2), unsigned(kFpgaStatusBody));
  TEST_ASSERT_EQUAL_MESSAGE(kFpgaStatusBody, v.payload_len - 2, message);
  snprintf(message, sizeof message, "write_status gives the bytes of %s", vector);
  TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(v.payload + 2, body, kFpgaStatusBody, message);
}

void test_status_bodies_match_the_vectors() {
  FpgaStatusInfo running;
  running.state = kFpgaStateRunning;
  running.size = 1234;
  running.crc = 0xDEADBEEF;
  running.cycles = 5000000123ull;
  running.run = run_of(kFpgaTimer, 0, 2000, 0);
  running.autorun = kAutorunThis;
  running.ports = 3;
  running.watches = 1;
  running.arena = 512;
  running.heap_free = 180000;
  running.heap_block = 110000;
  running.space = 1400000;
  check_status("fpga_status_reply_running", running);

  FpgaStatusInfo crc;
  crc.heap_free = 180000;
  crc.heap_block = 110000;
  crc.space = 1400000;
  crc.problem.set(kProblemCrc, 0xDEADBEEF, 0x12345678);
  check_status("fpga_status_reply_crc_problem", crc);

  FpgaStatusInfo oscillation = running;
  oscillation.state = kFpgaStateStopped;
  oscillation.cycles = 41;
  oscillation.run = run_of(kFpgaFastest, 0, 0, 0);
  oscillation.autorun = kAutorunOther;
  kvfpga_error e = {18, 2, 7, 0, 0, 256, 0};
  oscillation.problem.set_core(kProblemRunFailed, e);
  check_status("fpga_status_reply_oscillation", oscillation);
}

// ---- Autorun ----

void test_autorun_record_round_trips() {
  AutorunRecord a;
  a.crc = 0xDEADBEEF;
  a.run = run_of(kFpgaTimer, 0, 2000, 0);
  uint8_t bytes[AutorunRecord::kBytes];
  a.write(bytes);
  AutorunRecord b;
  TEST_ASSERT_TRUE_MESSAGE(AutorunRecord::read(bytes, sizeof bytes, b), "a record written reads back");
  snprintf(message, sizeof message, "read back: crc 0x%x mode %u clock %u milli_hz %u; expected 0xdeadbeef, 0, 0, 2000",
           unsigned(b.crc), b.run.mode, b.run.clock_port, unsigned(b.run.milli_hz));
  TEST_ASSERT_TRUE_MESSAGE(b.crc == a.crc && b.run.mode == kFpgaTimer && b.run.clock_port == 0 && b.run.milli_hz == 2000, message);
  TEST_ASSERT_FALSE_MESSAGE(AutorunRecord::read(bytes, sizeof bytes - 1, b), "a shorter file is not a record");
  bytes[0] = 'X';
  TEST_ASSERT_FALSE_MESSAGE(AutorunRecord::read(bytes, sizeof bytes, b), "another magic is not a record");
}

}  // namespace

void setUp() {}
void tearDown() {}

int main() {
  UNITY_BEGIN();
  conformance::load_vectors();
  load_kbit();
  RUN_TEST(test_load_in_order_then_crc);
  RUN_TEST(test_load_refusals_say_their_problem);
  RUN_TEST(test_run_round_trips_the_vector);
  RUN_TEST(test_run_checks_the_clock_and_the_rate);
  RUN_TEST(test_pins_come_from_the_kbit);
  RUN_TEST(test_runner_counts_on_the_pins_and_touches_only_its_own);
  RUN_TEST(test_runner_debounces_inputs_when_asked);
  RUN_TEST(test_free_mode_follows_the_inputs);
  RUN_TEST(test_watch_reply_reads_the_signals);
  RUN_TEST(test_status_bodies_match_the_vectors);
  RUN_TEST(test_autorun_record_round_trips);
  RUN_TEST(test_block_pins_are_planned_with_their_role);
  RUN_TEST(test_a_port_may_read_the_pad_its_block_drives_without_debounce);
  RUN_TEST(test_a_design_with_blocks_needs_a_clock);
  RUN_TEST(test_runner_runs_the_blocks_edge_by_edge);
  RUN_TEST(test_runner_records_a_run_with_blocks_that_replays_the_same);
  RUN_TEST(test_runner_records_pins_and_a_reset_between_edges);
  RUN_TEST(test_record_reply_bodies_are_the_vectors);
  RUN_TEST(test_pins_with_an_enable_are_planned_as_inputs_that_also_drive);
  RUN_TEST(test_a_tri_state_pin_gets_its_level_before_its_driver_and_is_released_before_a_new_level);
  RUN_TEST(test_an_inout_reads_outside_while_released_and_its_own_data_while_driven);
  return UNITY_END();
}
