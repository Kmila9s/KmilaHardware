// The board clock (lib/kmila_clock): window, waits, lost edges, frequency range (docs/PROTOCOLO.md, D-HW12).
// Run: pio test -e native -f test_clock
#include <stdio.h>
#include <unity.h>

#include "kmila_clock.h"

using namespace kmila;

namespace {

char message[200];

// Runs `halves` timer half periods of `half_us` from `*now`; returns how many cycles were issued.
uint32_t run_halves(BoardClock& c, int halves, uint32_t half_us, uint32_t* now) {
  uint32_t before = c.issued();
  for (int i = 0; i < halves; i++) {
    *now += half_us;
    c.on_half_period(*now);
  }
  return c.issued() - before;
}

void test_half_period_rounds_and_refuses_out_of_range() {
  struct Case { uint32_t mhz, half; } cases[] = {
      {50000, 10000},       // 50 Hz → 20 ms period
      {500, 1000000},       // 0.5 Hz → 2 s period
      {3000000, 167},       // 3 kHz → 333.3 µs period → 166.67 µs half → 167
      {10000000, 50},       // 10 kHz, the top
      {10, 50000000},       // 0.01 Hz, the bottom
      {9, 0}, {10000001, 0}, {0, 0},
  };
  for (const auto& k : cases) {
    uint32_t got = BoardClock::half_period_us(k.mhz);
    snprintf(message, sizeof message, "%lu mHz: half period expected %lu µs, got %lu", (unsigned long)k.mhz,
             (unsigned long)k.half, (unsigned long)got);
    TEST_ASSERT_EQUAL_UINT32_MESSAGE(k.half, got, message);
  }
}

void test_timer_issues_one_cycle_per_period_within_the_window() {
  BoardClock c;
  uint32_t now = 0;
  c.start(kClockFromTimer, 5, now);
  uint32_t issued = run_halves(c, 10, 1000, &now);  // 5 periods
  snprintf(message, sizeof message, "10 half periods with a window of 5 and a host that applied nothing: expected 5 cycles, got %lu",
           (unsigned long)issued);
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(5, issued, message);
  TEST_ASSERT_FALSE_MESSAGE(c.waiting(), "with exactly the window issued the clock is not waiting yet");
}

void test_timer_waits_for_the_host_and_never_loses_a_cycle() {
  BoardClock c;
  uint32_t now = 0;
  c.start(kClockFromTimer, 2, now);
  run_halves(c, 4, 1000, &now);  // issues 2 (window full)
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(2, c.issued(), "window 2: the first 2 cycles are issued");
  run_halves(c, 1, 1000, &now);  // the next rising half finds the window full → waits
  TEST_ASSERT_TRUE_MESSAGE(c.waiting(), "window full at a rising half: the clock must wait for the host");
  uint32_t wait_started = now;
  run_halves(c, 6, 1000, &now);  // more halves while waiting change nothing
  snprintf(message, sizeof message, "while waiting no cycle may be issued; issued went to %lu", (unsigned long)c.issued());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(2, c.issued(), message);

  bool issued_now = false;
  now += 500;
  TEST_ASSERT_EQUAL_MESSAGE(kOk, c.on_done(1, now, &issued_now), "the host applied 1 of 2: valid");
  TEST_ASSERT_TRUE_MESSAGE(issued_now, "the window opened while waiting: the waited cycle must be issued at once");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(3, c.issued(), "the waited cycle is the third");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(1, c.level(), "the waited cycle raises the clock");
  ClockCounters k = c.counters(now);
  snprintf(message, sizeof message, "one wait of %lu µs expected; counters say %lu wait(s), %lu µs, %lu lost",
           (unsigned long)(now - wait_started), (unsigned long)k.waits, (unsigned long)k.waited_us, (unsigned long)k.lost);
  TEST_ASSERT_TRUE_MESSAGE(k.waits == 1 && k.waited_us == now - wait_started && k.lost == 0, message);
}

void test_counters_include_a_wait_still_going_on() {
  BoardClock c;
  uint32_t now = 0;
  c.start(kClockFromTimer, 1, now);
  run_halves(c, 3, 100, &now);  // issue 1, fall, wait
  TEST_ASSERT_TRUE_MESSAGE(c.waiting(), "window 1 and nothing applied: waiting after the second rising half");
  ClockCounters k = c.counters(now + 2500);
  snprintf(message, sizeof message, "a wait going on for 2500 µs must count 2500 µs; got %lu", (unsigned long)k.waited_us);
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(2500, k.waited_us, message);
}

void test_host_cannot_apply_more_than_issued() {
  BoardClock c;
  uint32_t now = 0;
  c.start(kClockFromTimer, 4, now);
  run_halves(c, 2, 100, &now);  // 1 issued
  bool issued_now;
  TEST_ASSERT_EQUAL_MESSAGE(kBadArgument, c.on_done(2, now, &issued_now), "applying 2 cycles when 1 was issued is an error");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, c.on_done(1, now, &issued_now), "applying the 1 issued is fine");
  TEST_ASSERT_EQUAL_MESSAGE(kOk, c.on_done(0, now, &issued_now), "an older CLOCK_DONE (0 after 1) changes nothing and is not an error");
}

void test_pin_edges_beyond_the_window_are_lost_and_counted() {
  BoardClock c;
  c.start(kClockFromPin, 3, 0);
  int issued = 0;
  for (int i = 0; i < 10; i++)
    if (c.on_pin_edge()) issued++;
  ClockCounters k = c.counters(0);
  snprintf(message, sizeof message, "10 edges with a window of 3 and nothing applied: expected 3 issued and 7 lost; got %d issued, %lu lost",
           issued, (unsigned long)k.lost);
  TEST_ASSERT_TRUE_MESSAGE(issued == 3 && k.issued == 3 && k.lost == 7 && k.waits == 0, message);
  bool issued_now;
  c.on_done(3, 0, &issued_now);
  TEST_ASSERT_FALSE_MESSAGE(issued_now, "a pin source never issues a waited cycle: it does not wait");
  TEST_ASSERT_TRUE_MESSAGE(c.on_pin_edge(), "after the host caught up the next edge is issued");
}

void test_a_stopped_clock_issues_nothing() {
  BoardClock c;
  uint32_t now = 0;
  c.start(kClockFromTimer, 10, now);
  run_halves(c, 2, 100, &now);
  c.stop(now);
  run_halves(c, 10, 100, &now);
  TEST_ASSERT_FALSE_MESSAGE(c.on_pin_edge(), "a stopped clock must not count a pin edge");
  snprintf(message, sizeof message, "a stopped clock must stay at 1 issued cycle; got %lu", (unsigned long)c.issued());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(1, c.issued(), message);
}

void test_a_cleared_clock_starts_the_next_session_at_cycle_zero() {
  BoardClock c;
  uint32_t now = 0;
  c.start(kClockFromTimer, 10, now);
  run_halves(c, 8, 100, &now);
  c.stop(now);
  c.clear();
  ClockCounters k = c.counters(now);
  snprintf(message, sizeof message,
           "after a session's clock is cleared the next session's INPUTs are stamped 0: expected 0 issued, 0 waits, 0 lost; "
           "got %lu issued, %lu waits, %lu lost",
           (unsigned long)k.issued, (unsigned long)k.waits, (unsigned long)k.lost);
  TEST_ASSERT_TRUE_MESSAGE(c.issued() == 0 && k.issued == 0 && k.waits == 0 && k.lost == 0, message);
  c.start(kClockFromTimer, 10, now);
  run_halves(c, 2, 100, &now);
  c.clear();
  snprintf(message, sizeof message, "clearing a running clock must not touch its counters: expected 1 issued, got %lu",
           (unsigned long)c.issued());
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(1, c.issued(), message);
}

}  // namespace

int main(int, char**) {
  UNITY_BEGIN();
  RUN_TEST(test_half_period_rounds_and_refuses_out_of_range);
  RUN_TEST(test_timer_issues_one_cycle_per_period_within_the_window);
  RUN_TEST(test_timer_waits_for_the_host_and_never_loses_a_cycle);
  RUN_TEST(test_counters_include_a_wait_still_going_on);
  RUN_TEST(test_host_cannot_apply_more_than_issued);
  RUN_TEST(test_pin_edges_beyond_the_window_are_lost_and_counted);
  RUN_TEST(test_a_stopped_clock_issues_nothing);
  RUN_TEST(test_a_cleared_clock_starts_the_next_session_at_cycle_zero);
  return UNITY_END();
}
