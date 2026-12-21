// The FPGA on the board's plain logic (lib/kmila_fpga, docs/PROTOCOLO.md «FPGA en la placa») against the real core:
// the load in chunks and each refusal's problem, FPGA_RUN's checks, the pins of a .kbit the PC linked for the board
// (conformance/kvfpga/board/counter8-esp32.kbit: the bench's 8-bit counter, cout[0..3] on LED, GPIO4, GPIO16, GPIO17
// and n_rst on BOOT), the runner on fake pins (only the .kbit's pins are touched, D-HW29), the watch and status bodies
// against conformance/frames.txt, and the autorun record.
// Run: pio test -e native -f test_fpga (from firmware/).
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unity.h>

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

void load_kbit() {
  const char* path = "../conformance/kvfpga/board/counter8-esp32.kbit";
  FILE* file = fopen(path, "rb");
  if (!file) {
    snprintf(message, sizeof message, "cannot open %s (run from firmware/; the host's FpgaBoardLinkTests rebuilds it)", path);
    TEST_FAIL_MESSAGE(message);
  }
  fseek(file, 0, SEEK_END);
  image_bytes = uint32_t(ftell(file));
  fseek(file, 0, SEEK_SET);
  image_words.assign((image_bytes + 3) / 4, 0);
  size_t got = fread(image_words.data(), 1, image_bytes, file);
  fclose(file);
  TEST_ASSERT_EQUAL_MESSAGE(image_bytes, got, "counter8-esp32.kbit was not read whole");
}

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
  // The counter's low nibble as the four output pins show it.
  unsigned nibble() const { return written[2] | written[4] << 1 | written[16] << 2 | written[17] << 3; }
};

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

void test_run_checks_the_clock_and_the_rate() {
  kvfpga* f = open_counter();  // ports: 0 clk (in, 1 bit), 1 n_rst (in), 2 cout (out, 8 bits)
  FpgaProblemRecord p;
  auto run = [](uint8_t mode, uint8_t clock, uint32_t milli_hz, uint32_t cycles) {
    FpgaRun r;
    r.mode = mode;
    r.clock_port = clock;
    r.milli_hz = milli_hz;
    r.cycles = cycles;
    return r;
  };
  TEST_ASSERT_EQUAL_MESSAGE(kOk, check_run(run(kFpgaTimer, 0, 2000, 0), f, 1, 1000000000, p), "clk at 2 Hz");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, check_run(run(kFpgaFastest, 0, 0, 10000), f, 1, 1000000000, p), "clk as fast as it goes");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, check_run(run(kFpgaFree, kFpgaNoClock, 0, 0), f, 1, 1000000000, p), "free, no clock");
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, check_run(run(kFpgaFree, 0, 0, 0), f, 1, 1000000000, p),
                            "free mode names no clock port");
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, check_run(run(3, 0, 0, 0), f, 1, 1000000000, p), "mode 3 does not exist");
  TEST_ASSERT_EQUAL_MESSAGE(kBadFrequency, check_run(run(kFpgaTimer, 0, 0, 0), f, 1, 1000000000, p),
                            "a timer at 0 Hz is past the board's range");
  p = FpgaProblemRecord{};
  AckStatus s = check_run(run(kFpgaTimer, 2, 2000, 0), f, 1, 1000000000, p);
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

FpgaRun run_of(uint8_t mode, uint8_t clock, uint32_t milli_hz, uint32_t cycles) {
  FpgaRun r;
  r.mode = mode;
  r.clock_port = clock;
  r.milli_hz = milli_hz;
  r.cycles = cycles;
  return r;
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
  return UNITY_END();
}
