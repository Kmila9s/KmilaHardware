// The input debouncer (lib/kmila_inputs): what counts as a new level, and the bounces it reports.
// Run: pio test -e native -f test_inputs
#include <stdio.h>
#include <unity.h>

#include "kmila_debounce.h"

using namespace kmila;

namespace {

char message[160];

void test_without_debounce_every_change_counts_at_once() {
  Debouncer d;
  d.reset(1, 0, 0);
  TEST_ASSERT_TRUE_MESSAGE(d.feed(0, 10), "debounce 0: a change from 1 to 0 must count at once");
  snprintf(message, sizeof message, "debounce 0: level after the change should be 0, got %u", d.level());
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(0, d.level(), message);
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(0, d.bounces(), "debounce 0: a clean change has no bounces");
  TEST_ASSERT_TRUE_MESSAGE(d.feed(1, 11), "debounce 0: the change back to 1 must count at once too");
}

void test_a_bouncing_press_counts_once_with_its_bounces() {
  Debouncer d;
  d.reset(1, 0, 5000);  // a button to ground with pull-up, 5 ms debounce (debug variant)
  // Press at 1000 µs bouncing 0-1-0-1-0, then held low.
  const uint32_t t[] = {1000, 1200, 1500, 1700, 2000};
  const uint8_t lv[] = {0, 1, 0, 1, 0};
  for (int i = 0; i < 5; i++) {
    snprintf(message, sizeof message, "the press must not count while bouncing (raw %u at %lu µs)", lv[i], (unsigned long)t[i]);
    TEST_ASSERT_FALSE_MESSAGE(d.feed(lv[i], t[i]), message);
  }
  TEST_ASSERT_FALSE_MESSAGE(d.feed(0, 6999), "the press must not count before holding 5 ms (held 4999 µs)");
  TEST_ASSERT_TRUE_MESSAGE(d.feed(0, 7000), "the press must count once low held 5 ms (since 2000 µs)");
  snprintf(message, sizeof message, "5 transitions with 1 real one are 4 bounces; got %u", d.bounces());
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(4, d.bounces(), message);
  TEST_ASSERT_FALSE_MESSAGE(d.feed(0, 9000), "a level that does not change must not count again");
}

void test_a_glitch_that_comes_back_is_not_a_press_nor_bounces_of_the_next() {
  Debouncer d;
  d.reset(1, 0, 5000);
  TEST_ASSERT_FALSE_MESSAGE(d.feed(0, 100), "a 50 µs glitch must not count");
  TEST_ASSERT_FALSE_MESSAGE(d.feed(1, 150), "the glitch returning to 1 must not count");
  TEST_ASSERT_FALSE_MESSAGE(d.feed(1, 6000), "holding the old level after a glitch changes nothing");
  TEST_ASSERT_FALSE_MESSAGE(d.feed(0, 10000), "a real press starts");
  TEST_ASSERT_TRUE_MESSAGE(d.feed(0, 15000), "the real press counts after 5 ms");
  snprintf(message, sizeof message, "the old glitch must not count as bounces of this press; got %u", d.bounces());
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(0, d.bounces(), message);
}

void test_time_wraps_around() {
  Debouncer d;
  d.reset(0, 0xFFFFF000u, 5000);
  TEST_ASSERT_FALSE_MESSAGE(d.feed(1, 0xFFFFF100u), "a change just before micros() wraps starts the wait");
  TEST_ASSERT_TRUE_MESSAGE(d.feed(1, 0x00000F00u), "the wait must survive micros() wrapping (5888 µs later)");
}

}  // namespace

int main(int, char**) {
  UNITY_BEGIN();
  RUN_TEST(test_without_debounce_every_change_counts_at_once);
  RUN_TEST(test_a_bouncing_press_counts_once_with_its_bounces);
  RUN_TEST(test_a_glitch_that_comes_back_is_not_a_press_nor_bounces_of_the_next);
  RUN_TEST(test_time_wraps_around);
  return UNITY_END();
}
