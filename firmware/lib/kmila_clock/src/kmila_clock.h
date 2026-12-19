// The board clock (docs/PROTOCOLO.md, «Reloj de la placa»; decision D-HW12): the board issues the design's cycles and
// Kmila runs exactly one per cycle issued. The board never runs more than `window` cycles ahead of the cycles the host
// says it applied:
//   - timer source: with the window full the clock waits for the host (no cycle is ever lost) and counts the wait;
//   - pin source: an oscillator or a button cannot wait, so an edge that comes with the window full is counted lost.
// Plain logic without Arduino headers (tested natively); the firmware calls it from its timer, its pin and its serial
// loop with a lock held.
#pragma once
#include <stdint.h>

#include "kmila_proto.h"

namespace kmila {

struct ClockCounters {
  uint32_t issued;
  uint32_t waits;
  uint32_t waited_us;
  uint32_t lost;
};

class BoardClock {
 public:
  // Frequency range of the timer, in millihertz: 0.01 Hz .. 10 kHz (half period 50 s .. 50 µs).
  static constexpr uint32_t kMinMilliHz = 10;
  static constexpr uint32_t kMaxMilliHz = 10000000;

  // The timer's half period in µs for a frequency in millihertz (rounded to the nearest µs), or 0 out of range.
  static uint32_t half_period_us(uint32_t milli_hz) {
    if (milli_hz < kMinMilliHz || milli_hz > kMaxMilliHz) return 0;
    return uint32_t((500000000ULL + milli_hz / 2) / milli_hz);
  }

  void start(ClockSource source, uint32_t window, uint32_t now_us) {
    source_ = source;
    window_ = window;
    running_ = true;
    level_ = 0;
    waiting_ = false;
    issued_ = applied_ = waits_ = waited_us_ = lost_ = 0;
    wait_started_ = now_us;
  }

  void stop(uint32_t now_us) {
    close_wait(now_us);
    running_ = false;
    level_ = 0;
  }

  // Forgets the last run's counters (stop keeps them for CLOCK_STOP's report): a new session starts at cycle 0, and the
  // INPUTs it reports before its clock starts are stamped 0, as the host expects. Only on a stopped clock.
  void clear() {
    if (running_) return;  // a running clock's counters are the session's; release_all stops it first
    waiting_ = false;
    issued_ = applied_ = waits_ = waited_us_ = lost_ = 0;
  }

  bool running() const { return running_; }
  ClockSource source() const { return source_; }
  uint8_t level() const { return level_; }
  bool waiting() const { return waiting_; }
  uint32_t issued() const { return issued_; }
  uint32_t window() const { return window_; }

  // Timer source, once per half period. Returns the clock level to echo: it rises on an issued cycle and falls on the
  // next half period. With the window full it stays low and the wait starts (or goes on).
  uint8_t on_half_period(uint32_t now_us) {
    if (!running_) return 0;
    if (level_) {
      level_ = 0;
      return 0;
    }
    if (waiting_) return 0;
    if (issued_ - applied_ >= window_) {
      waiting_ = true;
      wait_started_ = now_us;
      waits_++;
      return 0;
    }
    issued_++;
    level_ = 1;
    return 1;
  }

  // Pin source, once per accepted edge (after debouncing). Returns true if it issued a cycle, false if it was lost.
  bool on_pin_edge() {
    if (!running_) return false;
    if (issued_ - applied_ >= window_) {
      lost_++;
      return false;
    }
    issued_++;
    return true;
  }

  // The host applied `applied` cycles. A waiting timer whose window opens issues the waited cycle at once and sets
  // *issued_now, so the firmware restarts its timer from this instant. Applying more cycles than were issued is the
  // host's error (kBadArgument); a smaller value than a previous one is an older message and changes nothing.
  AckStatus on_done(uint32_t applied, uint32_t now_us, bool* issued_now) {
    *issued_now = false;
    if (applied > issued_) return kBadArgument;
    if (applied > applied_) applied_ = applied;
    if (waiting_ && issued_ - applied_ < window_) {
      close_wait(now_us);
      issued_++;
      level_ = 1;
      *issued_now = true;
    }
    return kOk;
  }

  // Counters as of now (a wait still going on counts up to now).
  ClockCounters counters(uint32_t now_us) const {
    ClockCounters c{issued_, waits_, waited_us_, lost_};
    if (waiting_) c.waited_us += uint32_t(now_us - wait_started_);
    return c;
  }

 private:
  void close_wait(uint32_t now_us) {
    if (!waiting_) return;
    waited_us_ += uint32_t(now_us - wait_started_);
    waiting_ = false;
  }

  ClockSource source_ = kClockFromTimer;
  uint32_t window_ = 1;
  bool running_ = false;
  uint8_t level_ = 0;
  bool waiting_ = false;
  uint32_t issued_ = 0;
  uint32_t applied_ = 0;
  uint32_t waits_ = 0;
  uint32_t waited_us_ = 0;
  uint32_t lost_ = 0;
  uint32_t wait_started_ = 0;
};

}  // namespace kmila
