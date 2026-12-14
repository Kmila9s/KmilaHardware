// Pin ownership (lib/kmila_pins): one owner per pin; releasing a function frees only its pins.
// Run: pio test -e native -f test_pins
#include <stdio.h>
#include <unity.h>

#include "kmila_pins.h"

using namespace kmila;

namespace {

char message[160];

void test_a_pin_has_one_owner() {
  PinOwners owners;
  TEST_ASSERT_TRUE_MESSAGE(owners.available(4, kOwnerClock), "a free pin is available to the clock");
  owners.claim(4, kOwnerClock);
  TEST_ASSERT_TRUE_MESSAGE(owners.available(4, kOwnerClock), "the clock may take its own pin again");
  TEST_ASSERT_FALSE_MESSAGE(owners.available(4, kOwnerDisplay0), "a display may not take the clock's pin");
  TEST_ASSERT_FALSE_MESSAGE(owners.available(4, kOwnerBinding), "CONFIG_PIN may not take the clock's pin");
  TEST_ASSERT_FALSE_MESSAGE(owners.available(64, kOwnerBinding), "a pin past the table is never available");
}

void test_release_frees_only_that_function() {
  PinOwners owners;
  owners.claim(18, kOwnerDisplay0);
  owners.claim(19, kOwnerDisplay0);
  owners.claim(20, kOwnerDisplay0 + 1);
  owners.claim(2, kOwnerClock);
  int released = 0;
  uint8_t which[4];
  owners.release_all_of(kOwnerDisplay0, [&](uint8_t pin) { which[released++] = pin; });
  snprintf(message, sizeof message, "releasing display 0 must free pins 18 and 19 only; freed %d pin(s)", released);
  TEST_ASSERT_TRUE_MESSAGE(released == 2 && which[0] == 18 && which[1] == 19, message);
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOwnerDisplay0 + 1, owners.owner(20), "display 1 keeps its pin");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOwnerClock, owners.owner(2), "the clock keeps its pin");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOwnerNone, owners.owner(18), "a released pin is free");
}

}  // namespace

int main(int, char**) {
  UNITY_BEGIN();
  RUN_TEST(test_a_pin_has_one_owner);
  RUN_TEST(test_release_frees_only_that_function);
  return UNITY_END();
}
