// KmilaHardware bridge firmware (M-Puente, docs/ARQUITECTURA.md): the board is Kmila's hands and eyes.
// It keeps no design: Kmila runs the HDL and tells the board which pins to drive; the board reports its inputs.
// Protocol v0: docs/PROTOCOLO.md. Variants: KMILA_VARIANT_DEBUG=1 (LOG/STATS, 5 ms debounce) or 0 (raw: I/O only).
#include <Arduino.h>

#include "kmila_proto.h"

#if defined(KMILA_BOARD_ESP32_DEVKITC)
#include "board_esp32_devkitc.h"
#else
#error "No board selected: build with -DKMILA_BOARD_<ID> (see platformio.ini)."
#endif

#ifndef KMILA_VARIANT_DEBUG
#error "Build with -DKMILA_VARIANT_DEBUG=1 (debug) or 0 (raw)."
#endif
#ifndef KMILA_BAUD
#define KMILA_BAUD 115200
#endif

using namespace kmila;

namespace {

constexpr uint8_t kMaxPin = 64;
constexpr uint8_t kUnconfigured = 0xFF;
// With no frame from Kmila for this long (it pings every second during a run), every pin goes back to input.
constexpr uint32_t kSessionTimeoutMs = 3000;
#if KMILA_VARIANT_DEBUG
constexpr uint32_t kDebounceUs = 5000;
constexpr uint32_t kStatsEveryMs = 5000;
#endif

uint8_t mode_of[kMaxPin];      // PinMode, or kUnconfigured
uint8_t level_of[kMaxPin];     // last level reported (inputs)
uint32_t changed_at[kMaxPin];  // micros() of the last raw change (debug debounce)

uint8_t rx[kMaxEncoded];
size_t rx_len = 0;
bool rx_overflow = false;
uint8_t tx_seq = 0;
uint32_t last_frame_ms = 0;
bool session = false;

#if KMILA_VARIANT_DEBUG
uint32_t frames_ok = 0, frames_bad_crc = 0, writes = 0, edges = 0;
uint32_t last_stats_ms = 0;
#endif

bool in_list(const uint8_t* list, size_t n, uint8_t pin) {
  for (size_t i = 0; i < n; i++)
    if (list[i] == pin) return true;
  return false;
}
#define IN(list, pin) in_list(list, sizeof(list), pin)

void send(uint8_t type, uint8_t seq, const uint8_t* body, uint8_t len) {
  Frame f;
  f.type = type;
  f.seq = seq;
  f.body_len = len;
  if (len) memcpy(f.body, body, len);
  uint8_t wire[kMaxWire];
  size_t n = frame_encode(f, wire);
  Serial.write(wire, n);
}

void ack(uint8_t order_seq, AckStatus status) {
  const uint8_t body[2] = {order_seq, status};
  send(kAck, tx_seq++, body, 2);
}

void send_input(uint8_t pin, uint8_t level) {
  uint32_t t = micros();
  const uint8_t body[6] = {pin, level, uint8_t(t), uint8_t(t >> 8), uint8_t(t >> 16), uint8_t(t >> 24)};
  send(kInput, tx_seq++, body, 6);
}

#if KMILA_VARIANT_DEBUG
void log_line(uint8_t level, const char* text) {
  uint8_t body[2 + 200];
  size_t n = strnlen(text, 200);
  body[0] = level;
  body[1] = uint8_t(n);
  memcpy(body + 2, text, n);
  send(kLog, tx_seq++, body, uint8_t(2 + n));
}

void send_stats() {
  uint8_t body[16];
  const uint32_t values[4] = {frames_ok, frames_bad_crc, writes, edges};
  for (int i = 0; i < 4; i++)
    for (int b = 0; b < 4; b++) body[4 * i + b] = uint8_t(values[i] >> (8 * b));
  send(kStats, tx_seq++, body, 16);
}
#define DEBUG_LOG(level, ...)                         \
  do {                                                \
    char line_[160];                                  \
    snprintf(line_, sizeof line_, __VA_ARGS__);       \
    log_line(level, line_);                           \
  } while (0)
#else
#define DEBUG_LOG(level, ...) \
  do {                        \
  } while (0)
#endif

void release_all_pins() {
  for (uint8_t pin = 0; pin < kMaxPin; pin++) {
    if (mode_of[pin] != kUnconfigured) pinMode(pin, INPUT);
    mode_of[pin] = kUnconfigured;
  }
}

void hello(const Frame& f) {
  const size_t id_len = strlen(KMILA_BOARD_ID);
  uint8_t body[6 + 32];
  body[0] = kProtocolVersion;
  body[1] = KMILA_FW_MAJOR;
  body[2] = KMILA_FW_MINOR;
  body[3] = KMILA_FW_PATCH;
  body[4] = KMILA_VARIANT_DEBUG ? 1 : 0;
  body[5] = uint8_t(id_len);
  memcpy(body + 6, KMILA_BOARD_ID, id_len);
  send(kHelloReply, f.seq, body, uint8_t(6 + id_len));
  session = true;
  DEBUG_LOG(1, "hello: protocol v%u from host", f.body_len ? f.body[0] : 0);
}

void config_pin(const Frame& f) {
  if (f.body_len != 3) return ack(f.seq, kBadLength);
  const uint8_t pin = f.body[0], mode = f.body[1], level = f.body[2];
  if (mode > kModeOutput || level > 1) return ack(f.seq, kBadArgument);
  bool allowed = pin < kMaxPin &&
                 (mode == kModeOutput        ? IN(kOutputPins, pin)
                  : mode == kModeInputPullUp ? IN(kPullUpPins, pin)
                  : mode == kModeInputPullDown ? IN(kPullDownPins, pin)
                                         : IN(kInputPins, pin));
  if (!allowed) {
    DEBUG_LOG(2, "pin %u refused for mode %u (reserved, nonexistent or without that capability)", pin, mode);
    return ack(f.seq, kPinNotAllowed);
  }
  if (mode == kModeOutput) {
    digitalWrite(pin, level);  // set the level before enabling the driver: no glitch
    pinMode(pin, OUTPUT);
  } else {
    pinMode(pin, mode == kModeInputPullUp ? INPUT_PULLUP : mode == kModeInputPullDown ? INPUT_PULLDOWN : INPUT);
  }
  mode_of[pin] = mode;
  ack(f.seq, kOk);
  if (mode != kModeOutput) {
    delayMicroseconds(50);  // let the pull settle before the first read
    level_of[pin] = uint8_t(digitalRead(pin));
    changed_at[pin] = micros();
    send_input(pin, level_of[pin]);
  }
  DEBUG_LOG(1, "pin %u configured as mode %u", pin, mode);
}

void write_pins(const Frame& f) {
  if (f.body_len < 1 || f.body_len != 1 + 2 * f.body[0]) return ack(f.seq, kBadLength);
  for (uint8_t i = 0; i < f.body[0]; i++) {
    const uint8_t pin = f.body[1 + 2 * i];
    if (pin >= kMaxPin || mode_of[pin] != kModeOutput) {
      DEBUG_LOG(2, "write to pin %u, which is not an output", pin);
      return ack(f.seq, kPinNotOutput);
    }
  }
  for (uint8_t i = 0; i < f.body[0]; i++) digitalWrite(f.body[1 + 2 * i], f.body[2 + 2 * i] ? HIGH : LOW);
#if KMILA_VARIANT_DEBUG
  writes++;
#endif
}

void handle(const Frame& f) {
  switch (f.type) {
    case kHello: return hello(f);
    case kConfigPin: return config_pin(f);
    case kWrite: return write_pins(f);
    case kReset:
      release_all_pins();
      DEBUG_LOG(1, "reset: every pin is an input");
      return ack(f.seq, kOk);
    case kPing: return send(kPong, f.seq, nullptr, 0);
    default:
      DEBUG_LOG(2, "unknown message type 0x%02x", f.type);
      return ack(f.seq, kUnknownType);
  }
}

void read_serial() {
  while (Serial.available() > 0) {
    const uint8_t b = uint8_t(Serial.read());
    if (b != 0) {
      if (rx_len < sizeof rx) rx[rx_len++] = b;
      else rx_overflow = true;
      continue;
    }
    if (rx_len > 0 && !rx_overflow) {
      Frame f;
      DecodeResult r = frame_decode(rx, rx_len, f);
      if (r == kDecoded) {
#if KMILA_VARIANT_DEBUG
        frames_ok++;
#endif
        last_frame_ms = millis();
        handle(f);
      } else if (r == kCrcMismatch) {
#if KMILA_VARIANT_DEBUG
        frames_bad_crc++;
#endif
        ack(0, kBadCrc);
      }
    }
    rx_len = 0;
    rx_overflow = false;
  }
}

void scan_inputs() {
  for (uint8_t pin = 0; pin < kMaxPin; pin++) {
    const uint8_t mode = mode_of[pin];
    if (mode == kUnconfigured || mode == kModeOutput) continue;
    const uint8_t level = uint8_t(digitalRead(pin));
    if (level == level_of[pin]) {
      changed_at[pin] = micros();
      continue;
    }
#if KMILA_VARIANT_DEBUG
    if (micros() - changed_at[pin] < kDebounceUs) continue;  // must hold the new level for the debounce time
    edges++;
#endif
    level_of[pin] = level;
    send_input(pin, level);
  }
}

}  // namespace

void setup() {
  memset(mode_of, kUnconfigured, sizeof mode_of);
  Serial.begin(KMILA_BAUD);
}

void loop() {
  read_serial();
  if (session && millis() - last_frame_ms > kSessionTimeoutMs) {
    release_all_pins();
    session = false;
    DEBUG_LOG(2, "no frame from Kmila for %lu ms: every pin back to input", (unsigned long)kSessionTimeoutMs);
  }
  scan_inputs();
#if KMILA_VARIANT_DEBUG
  if (session && millis() - last_stats_ms >= kStatsEveryMs) {
    last_stats_ms = millis();
    send_stats();
  }
#endif
}
