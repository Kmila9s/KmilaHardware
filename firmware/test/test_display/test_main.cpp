// The 7-segment display driver (lib/kmila_display): scan order, polarity, persistence, wiring checks, pad sampling.
// Run: pio test -e native -f test_display
#include <stdio.h>
#include <string.h>
#include <unity.h>

#include <initializer_list>

#include "kmila_display.h"

using namespace kmila;

namespace {

char message[256];

// A board with a pad per pin that remembers what was written, in order.
struct FakePins : PinIo {
  uint8_t level[64] = {};
  struct Write { uint8_t pin, level; } log[512];
  int writes = 0;
  void write(uint8_t pin, uint8_t l) override {
    level[pin] = l;
    if (writes < 512) log[writes++] = {pin, l};
  }
  uint8_t read(uint8_t pin) override { return level[pin]; }
};

// Common anode, transistors that select a digit with a low level: segments and digits active low.
DisplayWiring four_digits(uint8_t flags) {
  DisplayWiring w{};
  w.digits = 4;
  w.flags = flags;
  w.refresh_hz = 100;
  const uint8_t segs[8] = {18, 19, 21, 22, 23, 25, 26, kNoPin};
  const uint8_t digs[4] = {27, 32, 33, 14};
  memcpy(w.seg_pins, segs, 8);
  memcpy(w.digit_pins, digs, 4);
  return w;
}

// The segments a pad sample shows (logical), or 0xFF when no digit or more than one is selected.
uint8_t lit_digit(const DisplayWiring& w, uint8_t digit_pads, bool active_low) {
  int found = -1;
  for (int d = 0; d < w.digits; d++) {
    bool on = ((digit_pads >> d) & 1) != (active_low ? 1 : 0);
    if (on) {
      if (found >= 0) return 0xFF;
      found = d;
    }
  }
  return found < 0 ? 0xFF : uint8_t(found);
}

void test_wiring_checks() {
  DisplayWiring w = four_digits(0);
  TEST_ASSERT_EQUAL_MESSAGE(kOk, SevenSegDisplay::check(w), "4 digits at 100 Hz with a..g wired is valid");
  DisplayWiring no_g = w;
  no_g.seg_pins[6] = kNoPin;
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, SevenSegDisplay::check(no_g), "segment g unwired must be refused (only dp may be)");
  DisplayWiring nine = w;
  nine.digits = 9;
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, SevenSegDisplay::check(nine), "9 digits must be refused (max 8: sel is one byte)");
  DisplayWiring fast = w;
  fast.refresh_hz = 3000;  // 4 × 3000 slots/s = 83 µs per slot
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, SevenSegDisplay::check(fast), "a slot under 100 µs must be refused");
  DisplayWiring single{};
  single.digits = 1;
  single.refresh_hz = 50;
  const uint8_t segs[8] = {18, 19, 21, 22, 23, 25, 26, kNoPin};
  memcpy(single.seg_pins, segs, 8);
  single.digit_pins[0] = kNoPin;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, SevenSegDisplay::check(single), "one digit with its common tied (no digit pin) is valid");
  DisplayWiring two_no_pin = w;
  two_no_pin.digit_pins[1] = kNoPin;
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, SevenSegDisplay::check(two_no_pin), "a multi-digit display needs every digit pin");
}

void test_configure_turns_everything_off_with_the_right_polarity() {
  FakePins pins;
  memset(pins.level, 0xAA, sizeof pins.level);
  SevenSegDisplay d;
  d.configure(four_digits(kSegmentsActiveLow | kDigitsActiveLow), pins);
  for (uint8_t p : {18, 19, 21, 22, 23, 25, 26, 27, 32, 33, 14}) {
    snprintf(message, sizeof message, "active low: pin %u must be high (off) after configure, is %u", p, pins.level[p]);
    TEST_ASSERT_EQUAL_UINT8_MESSAGE(1, pins.level[p], message);
  }
  snprintf(message, sizeof message, "slot of 4 digits at 100 Hz expected 2500 µs, got %lu", (unsigned long)d.slot_us());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(2500, d.slot_us(), message);
}

void test_scan_lights_one_digit_at_a_time_and_never_ghosts() {
  FakePins pins;
  SevenSegDisplay d;
  DisplayWiring w = four_digits(kSegmentsActiveLow | kDigitsActiveLow);
  d.configure(w, pins);
  const uint8_t digits[4] = {0x06, 0x5B, 0x4F, 0x66};  // 1 2 3 4
  TEST_ASSERT_TRUE_MESSAGE(d.set_digits(0, 4, digits), "4 digits from 0 fit a 4-digit display");
  for (int slot = 0; slot < 8; slot++) {
    pins.writes = 0;
    uint8_t on = d.scan(pins);
    uint8_t digit_pads, seg_pads;
    d.sample(pins, &digit_pads, &seg_pads);
    uint8_t seen = lit_digit(w, digit_pads, true);
    snprintf(message, sizeof message, "slot %d: exactly digit %u must be on; pads say %02x", slot, on, digit_pads);
    TEST_ASSERT_EQUAL_UINT8_MESSAGE(on, seen, message);
    uint8_t shown = uint8_t(~seg_pads);  // active low
    snprintf(message, sizeof message, "slot %d: digit %u must show %02x, the pads show %02x", slot, on, digits[on], uint8_t(shown & 0x7F));
    TEST_ASSERT_EQUAL_HEX8_MESSAGE(digits[on], shown & 0x7F, message);
    // No ghosting: the old digit goes off before any segment changes, the new one goes on after all of them.
    snprintf(message, sizeof message, "slot %d: the first write must turn the previous digit off and the last turn digit %u on", slot, on);
    TEST_ASSERT_TRUE_MESSAGE(pins.log[0].level == 1 && pins.log[pins.writes - 1].pin == w.digit_pins[on] && pins.log[pins.writes - 1].level == 0, message);
  }
}

void test_persistence_keeps_each_digit_while_the_design_scans_slowly() {
  FakePins pins;
  SevenSegDisplay d;
  d.configure(four_digits(kPersistence), pins);
  // A multiplexed design showing 1234: one digit selected per state, as it would scan.
  d.feed(0x06, 0x01);
  d.feed(0x5B, 0x02);
  d.feed(0x4F, 0x04);
  d.feed(0x66, 0x08);
  const uint8_t expected[4] = {0x06, 0x5B, 0x4F, 0x66};
  for (uint8_t i = 0; i < 4; i++) {
    snprintf(message, sizeof message, "persistence: digit %u must keep %02x, has %02x", i, expected[i], d.frame(i));
    TEST_ASSERT_EQUAL_HEX8_MESSAGE(expected[i], d.frame(i), message);
  }
  d.feed(0x3F, 0x01);  // digit 0 changes to 0; the rest keep theirs
  TEST_ASSERT_EQUAL_HEX8_MESSAGE(0x3F, d.frame(0), "the newly selected digit takes the new segments");
  TEST_ASSERT_EQUAL_HEX8_MESSAGE(0x66, d.frame(3), "a digit not selected keeps its last segments");
}

void test_without_persistence_only_the_selected_digit_shows() {
  FakePins pins;
  SevenSegDisplay d;
  d.configure(four_digits(0), pins);
  d.feed(0x06, 0x01);
  d.feed(0x5B, 0x02);
  snprintf(message, sizeof message, "no persistence: digit 0 must go blank when not selected, has %02x", d.frame(0));
  TEST_ASSERT_EQUAL_HEX8_MESSAGE(0x00, d.frame(0), message);
  TEST_ASSERT_EQUAL_HEX8_MESSAGE(0x5B, d.frame(1), "no persistence: the selected digit shows the design's segments");
}

void test_digits_outside_the_display_are_refused() {
  FakePins pins;
  SevenSegDisplay d;
  d.configure(four_digits(0), pins);
  const uint8_t two[2] = {1, 2};
  TEST_ASSERT_FALSE_MESSAGE(d.set_digits(3, 2, two), "digits 3..4 of a 4-digit display must be refused");
  TEST_ASSERT_FALSE_MESSAGE(d.set_digits(0, 0, two), "zero digits must be refused");
  TEST_ASSERT_TRUE_MESSAGE(d.set_digits(2, 2, two), "digits 2..3 fit");
}

void test_active_high_wiring() {
  FakePins pins;
  SevenSegDisplay d;
  DisplayWiring w = four_digits(0);  // common cathode, digits selected high
  d.configure(w, pins);
  const uint8_t one[1] = {0x06};
  d.set_digits(1, 1, one);
  d.scan(pins);  // digit 1 on
  uint8_t digit_pads, seg_pads;
  d.sample(pins, &digit_pads, &seg_pads);
  snprintf(message, sizeof message, "active high: digit 1 high and b, c high expected (digits 02, segs 06); pads %02x / %02x", digit_pads, seg_pads);
  TEST_ASSERT_TRUE_MESSAGE(digit_pads == 0x02 && seg_pads == 0x06, message);
}

}  // namespace

int main(int, char**) {
  UNITY_BEGIN();
  RUN_TEST(test_wiring_checks);
  RUN_TEST(test_configure_turns_everything_off_with_the_right_polarity);
  RUN_TEST(test_scan_lights_one_digit_at_a_time_and_never_ghosts);
  RUN_TEST(test_persistence_keeps_each_digit_while_the_design_scans_slowly);
  RUN_TEST(test_without_persistence_only_the_selected_digit_shows);
  RUN_TEST(test_digits_outside_the_display_are_refused);
  RUN_TEST(test_active_high_wiring);
  return UNITY_END();
}
