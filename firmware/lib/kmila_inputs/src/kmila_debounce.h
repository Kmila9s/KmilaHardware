// Input debouncer (docs/PROTOCOLO.md, INPUT revision 1): a new level counts once it holds for the debounce time, and
// the extra transitions seen before that are the bounces the debug variant reports. With a debounce of 0 every raw
// change counts at once (the raw variant, or a clock pin fed by an oscillator).
// Plain C++ without Arduino headers: tested natively (pio test -e native).
#pragma once
#include <stdint.h>

namespace kmila {

class Debouncer {
 public:
  // Starts from a known level (the first read of the pin).
  void reset(uint8_t level, uint32_t now_us, uint32_t debounce_us) {
    stable_ = last_raw_ = level;
    since_ = now_us;
    debounce_us_ = debounce_us;
    transitions_ = 0;
    bounces_ = 0;
  }

  // Feeds one raw read. Returns true when the stable level changes: level() is then the new level and bounces() the
  // transitions it filtered besides the one that stuck.
  bool feed(uint8_t raw, uint32_t now_us) {
    if (raw != last_raw_) {
      last_raw_ = raw;
      since_ = now_us;
      if (transitions_ < 255) transitions_++;
    }
    if (uint32_t(now_us - since_) < debounce_us_) return false;
    if (last_raw_ == stable_) {
      transitions_ = 0;  // a glitch that came back and held: not a press, and not bounces of the next one
      return false;
    }
    stable_ = last_raw_;
    bounces_ = transitions_ > 0 ? uint8_t(transitions_ - 1) : 0;
    transitions_ = 0;
    return true;
  }

  uint8_t level() const { return stable_; }
  uint8_t bounces() const { return bounces_; }

 private:
  uint8_t stable_ = 0;
  uint8_t last_raw_ = 0;
  uint32_t since_ = 0;
  uint32_t debounce_us_ = 0;
  uint8_t transitions_ = 0;
  uint8_t bounces_ = 0;
};

}  // namespace kmila
