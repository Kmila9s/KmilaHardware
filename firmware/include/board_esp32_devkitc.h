// Pins of esp32-devkitc: must match boards/esp32-devkitc.json (BoardTests.Firmware_pin_tables_match_the_catalog checks it).
// The host refuses a reserved or input-only pin before sending; the board refuses it again (defence in depth).
#pragma once
#include <stdint.h>

#define KMILA_BOARD_ID "esp32-devkitc"

static const uint8_t kOutputPins[] = {0, 2, 4, 5, 12, 13, 14, 15, 16, 17, 18, 19, 21, 22, 23, 25, 26, 27, 32, 33};
static const uint8_t kInputPins[] = {0, 2, 4, 5, 12, 13, 14, 15, 16, 17, 18, 19, 21, 22, 23, 25, 26, 27, 32, 33, 34, 35, 36, 39};
static const uint8_t kPullUpPins[] = {0, 2, 4, 5, 12, 13, 14, 15, 16, 17, 18, 19, 21, 22, 23, 25, 26, 27, 32, 33};
static const uint8_t kPullDownPins[] = {0, 2, 4, 5, 12, 13, 14, 15, 16, 17, 18, 19, 21, 22, 23, 25, 26, 27, 32, 33};
