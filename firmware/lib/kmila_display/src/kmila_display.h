// A 7-segment display the board scans itself (docs/PROTOCOLO.md, «Displays»). The host sends logical segments (bit 0 =
// a … bit 6 = g, bit 7 = dp, 1 = lit; the bit order of Kmila's SevenSegPatterns) and which digits a multiplexed design
// selects; the board keeps one frame per digit and lights the digits one at a time with its own timer:
//   - with persistence, a selected digit keeps the segments it last showed, so a design that scans slowly still looks
//     steady (the semantics of the Visual widget seven-seg-bank's persistence);
//   - without it, the display shows exactly what the design drives: its scan in slow motion.
// The same driver serves M-FPGA-placa later, where the design runs on the board. Plain logic over an injected pin
// interface: tested natively (pio test -e native).
#pragma once
#include <stdint.h>
#include <string.h>

#include "kmila_proto.h"

namespace kmila {

// How the logic reaches the pins: digitalWrite and a read of the pad on the board, a recorder in the tests.
class PinIo {
 public:
  virtual void write(uint8_t pin, uint8_t level) = 0;
  virtual uint8_t read(uint8_t pin) = 0;

 protected:
  ~PinIo() = default;
};

struct DisplayWiring {
  uint8_t digits;          // 1..kMaxDigits
  uint8_t flags;           // DisplayFlag bits
  uint16_t refresh_hz;     // full scans per second
  uint8_t seg_pins[8];     // a..g, dp; kNoPin = not wired (only dp, or a single digit's common)
  uint8_t digit_pins[8];   // one per digit
};

class SevenSegDisplay {
 public:
  static constexpr uint8_t kMaxDigits = 8;
  // A slot shorter than this would keep the board's timer task too busy.
  static constexpr uint32_t kMinSlotUs = 100;

  // Why a wiring cannot be used, or kOk. Checks shape only; which pins the board allows is the caller's (PinOwners).
  static AckStatus check(const DisplayWiring& w) {
    if (w.digits < 1 || w.digits > kMaxDigits) return kBadArgument;
    if (w.refresh_hz < 1 || 1000000UL / (uint32_t(w.refresh_hz) * w.digits) < kMinSlotUs) return kBadArgument;
    for (int s = 0; s < 7; s++)
      if (w.seg_pins[s] == kNoPin) return kBadArgument;
    for (int d = 0; d < w.digits; d++)
      if (w.digit_pins[d] == kNoPin && w.digits != 1) return kBadArgument;
    return kOk;
  }

  // Takes the wiring (already checked) and turns everything off; every frame starts blank.
  void configure(const DisplayWiring& w, PinIo& io) {
    wiring_ = w;
    memset(frame_, 0, sizeof frame_);
    current_ = 0;
    configured_ = true;
    for (int s = 0; s < 8; s++)
      if (w.seg_pins[s] != kNoPin) io.write(w.seg_pins[s], seg_level(false));
    for (int d = 0; d < w.digits; d++)
      if (w.digit_pins[d] != kNoPin) io.write(w.digit_pins[d], digit_level(false));
  }

  void release() { configured_ = false; }
  bool configured() const { return configured_; }
  const DisplayWiring& wiring() const { return wiring_; }
  uint8_t frame(uint8_t digit) const { return frame_[digit]; }

  // Time each digit is on.
  uint32_t slot_us() const { return 1000000UL / (uint32_t(wiring_.refresh_hz) * wiring_.digits); }

  // DISPLAY_DIGITS: false when the digits fall outside the display.
  bool set_digits(uint8_t first, uint8_t n, const uint8_t* segs) {
    if (n == 0 || uint16_t(first) + n > wiring_.digits) return false;
    memcpy(frame_ + first, segs, n);
    return true;
  }

  // One DISPLAY_FEED state: what a multiplexed design drives now.
  void feed(uint8_t segs, uint8_t selected) {
    const bool keep = (wiring_.flags & kPersistence) != 0;
    for (uint8_t d = 0; d < wiring_.digits; d++) {
      if (selected & (1u << d)) frame_[d] = segs;
      else if (!keep) frame_[d] = 0;
    }
  }

  // One scan slot: the lit digit goes off, the segments of the next one are set, and it goes on (in that order, so
  // no digit ever shows another one's segments). Returns the digit now lit.
  uint8_t scan(PinIo& io) {
    const DisplayWiring& w = wiring_;
    if (w.digit_pins[current_] != kNoPin) io.write(w.digit_pins[current_], digit_level(false));
    current_ = uint8_t((current_ + 1) % w.digits);
    const uint8_t segs = frame_[current_];
    for (int s = 0; s < 8; s++)
      if (w.seg_pins[s] != kNoPin) io.write(w.seg_pins[s], seg_level((segs >> s) & 1));
    if (w.digit_pins[current_] != kNoPin) io.write(w.digit_pins[current_], digit_level(true));
    return current_;
  }

  // The pads as they are now (electrical levels): bit d of *digit_pads per digit pin, bit s of *seg_pads per segment
  // pin. For DISPLAY_TRACE: checking the scan without a display and without anyone at the board.
  void sample(PinIo& io, uint8_t* digit_pads, uint8_t* seg_pads) const {
    uint8_t dp = 0, sp = 0;
    for (int d = 0; d < wiring_.digits; d++)
      if (wiring_.digit_pins[d] != kNoPin && io.read(wiring_.digit_pins[d])) dp |= uint8_t(1u << d);
    for (int s = 0; s < 8; s++)
      if (wiring_.seg_pins[s] != kNoPin && io.read(wiring_.seg_pins[s])) sp |= uint8_t(1u << s);
    *digit_pads = dp;
    *seg_pads = sp;
  }

 private:
  uint8_t seg_level(bool lit) const { return uint8_t(lit != ((wiring_.flags & kSegmentsActiveLow) != 0)); }
  uint8_t digit_level(bool on) const { return uint8_t(on != ((wiring_.flags & kDigitsActiveLow) != 0)); }

  DisplayWiring wiring_{};
  uint8_t frame_[kMaxDigits] = {};
  uint8_t current_ = 0;
  bool configured_ = false;
};

}  // namespace kmila
