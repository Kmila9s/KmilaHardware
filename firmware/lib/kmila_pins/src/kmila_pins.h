// Which function owns each pin of the board: a CONFIG_PIN binding, the board clock (its source pin or its echo), a
// display, or the FPGA on the board. A pin has one owner; a function that wants a pin another one holds gets kPinInUse
// (docs/PROTOCOLO.md).
// Plain logic: tested natively (pio test -e native).
#pragma once
#include <stdint.h>
#include <string.h>

namespace kmila {

// How the logic reaches the pins (the displays, the FPGA on the board): the pads on the board, a recorder in the tests.
class PinIo {
 public:
  virtual void write(uint8_t pin, uint8_t level) = 0;
  virtual uint8_t read(uint8_t pin) = 0;

 protected:
  ~PinIo() = default;
};

enum PinOwner : uint8_t {
  kOwnerNone = 0,
  kOwnerBinding = 1,  // CONFIG_PIN
  kOwnerClock = 2,    // the clock's source pin or echo pin
  kOwnerDisplay0 = 3, // display n owns kOwnerDisplay0 + n
  kOwnerFpga = 0x80,  // the FPGA on the board (revision 3): the pins of its .kbit, until FPGA_STOP or FPGA_ERASE
};

class PinOwners {
 public:
  static constexpr uint8_t kPins = 64;

  PinOwners() { clear(); }

  void clear() { memset(owner_, kOwnerNone, sizeof owner_); }

  uint8_t owner(uint8_t pin) const { return pin < kPins ? owner_[pin] : uint8_t(kOwnerNone); }

  // True when `who` may take the pin: it is free or already `who`'s.
  bool available(uint8_t pin, uint8_t who) const { return pin < kPins && (owner_[pin] == kOwnerNone || owner_[pin] == who); }

  void claim(uint8_t pin, uint8_t who) {
    if (pin < kPins) owner_[pin] = who;
  }

  // Frees every pin `who` holds; calls release(pin) for each, so the firmware returns it to input.
  template <typename F>
  void release_all_of(uint8_t who, F release) {
    for (uint8_t pin = 0; pin < kPins; pin++)
      if (owner_[pin] == who) {
        owner_[pin] = kOwnerNone;
        release(pin);
      }
  }

 private:
  uint8_t owner_[kPins];
};

}  // namespace kmila
