// KmilaHardware bridge firmware (M-Puente, docs/ARQUITECTURA.md): the board is Kmila's hands and eyes.
// It keeps no design: Kmila runs the HDL and tells the board which pins to drive; the board reports its inputs.
// Protocol v0, revision 1: docs/PROTOCOLO.md. Revision 1 adds the board clock (the board issues the design's cycles,
// D-HW12), cycle-stamped inputs and 7-segment displays the board scans itself.
// Variants: KMILA_VARIANT_DEBUG=1 (LOG/STATS, 5 ms debounce with bounce counts, display traces) or 0 (raw: no
// watchers). This file only wires the plain-logic libraries (lib/kmila_*) to the ESP32: timers, interrupts, pads.
#include <Arduino.h>
#include <driver/gpio.h>
#include <esp_timer.h>

#include "kmila_clock.h"
#include "kmila_debounce.h"
#include "kmila_display.h"
#include "kmila_pins.h"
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

constexpr uint8_t kMaxPin = PinOwners::kPins;
constexpr uint8_t kMaxDisplays = 2;
// With no frame from Kmila for this long (it pings every second during a run), every pin goes back to input.
constexpr uint32_t kSessionTimeoutMs = 3000;
// Inputs: 5 ms debounce in the debug variant; the raw one forwards every change.
constexpr uint32_t kInputDebounceUs = KMILA_VARIANT_DEBUG ? 5000 : 0;
// CLOCK announcements: at once when half the window is unannounced (a slow clock: every cycle), else at most one every
// 20 ms (the link stays free for the outputs: one CLOCK is ~30 bytes on the wire), and one every 500 ms anyway.
constexpr uint32_t kClockReportMinUs = 20000;
constexpr uint32_t kClockHeartbeatUs = 500000;
constexpr uint32_t kTraceEveryMs = 200;
#if KMILA_VARIANT_DEBUG
constexpr uint32_t kStatsEveryMs = 5000;
#endif

// Guards what the timer task, the pin interrupt and the serial loop share: the clock and the display traces.
portMUX_TYPE shared = portMUX_INITIALIZER_UNLOCKED;

// The pins as the display driver sees them: digitalWrite, and the pad's real level (needs the input path enabled).
struct BoardPins : PinIo {
  void write(uint8_t pin, uint8_t level) override { digitalWrite(pin, level ? HIGH : LOW); }
  uint8_t read(uint8_t pin) override { return uint8_t(gpio_get_level(gpio_num_t(pin))); }
} board_pins;

PinOwners owners;
uint8_t mode_of[kMaxPin];  // PinMode of a CONFIG_PIN binding
Debouncer input_of[kMaxPin];

uint8_t rx[kMaxEncoded];
size_t rx_len = 0;
bool rx_overflow = false;
uint8_t tx_seq = 0;
uint32_t last_frame_ms = 0;
bool session = false;

// Board clock.
BoardClock board_clock;
bool clock_running = false;  // mirror of board_clock.running(), written only by loop()'s handlers
esp_timer_handle_t clock_timer = nullptr;
uint32_t clock_half_us = 0;
uint8_t clock_pin = kNoPin;
uint8_t clock_echo = kNoPin;
bool clock_falling = false;
uint32_t clock_debounce_us = 0;
Debouncer clock_pin_debouncer;
uint32_t last_clock_report_us = 0;
uint32_t last_reported_issued = 0xFFFFFFFFu;

// Displays.
struct DisplaySlot {
  SevenSegDisplay display;
  esp_timer_handle_t timer = nullptr;
  bool trace = false;
  bool collecting = false;
  uint8_t round_len = 0;
  uint8_t round[SevenSegDisplay::kMaxDigits][2];
  uint32_t round_t = 0;
  // Written by the timer task, read by the loop (under `shared`).
  volatile bool trace_ready = false;  // peeked without the lock by loop(); set and cleared under it
  uint8_t trace_n = 0;
  uint8_t trace_out[SevenSegDisplay::kMaxDigits][2];
  uint32_t trace_t = 0;
  uint32_t last_trace_ms = 0;
};
DisplaySlot displays[kMaxDisplays];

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

// Whether the board allows `pin` in protocol mode `mode` (0–2 inputs, 3 output).
bool pin_allowed(uint8_t pin, uint8_t mode) {
  if (pin >= kMaxPin) return false;
  switch (mode) {
    case kModeOutput: return IN(kOutputPins, pin);
    case kModeInputPullUp: return IN(kPullUpPins, pin);
    case kModeInputPullDown: return IN(kPullDownPins, pin);
    default: return IN(kInputPins, pin);
  }
}

// The Arduino pin mode of a protocol input mode.
uint8_t arduino_input_mode(uint8_t mode) {
  return mode == kModeInputPullUp ? INPUT_PULLUP : mode == kModeInputPullDown ? INPUT_PULLDOWN : INPUT;
}

uint32_t get_u32(const uint8_t* p) { return uint32_t(p[0]) | uint32_t(p[1]) << 8 | uint32_t(p[2]) << 16 | uint32_t(p[3]) << 24; }
void put_u32(uint8_t* p, uint32_t v) {
  for (int b = 0; b < 4; b++) p[b] = uint8_t(v >> (8 * b));
}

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
  put_u32(body, frames_ok);
  put_u32(body + 4, frames_bad_crc);
  put_u32(body + 8, writes);
  put_u32(body + 12, edges);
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

uint32_t clock_issued() {
  portENTER_CRITICAL(&shared);
  uint32_t n = board_clock.issued();
  portEXIT_CRITICAL(&shared);
  return n;
}

// INPUT, revision 1: stamped with the cycles the board clock had issued, so the host applies it between that cycle and
// the next one whatever its own speed (docs/PROTOCOLO.md). The CLOCK that announces the next cycle always leaves after.
void send_input(uint8_t pin, uint8_t level, uint8_t bounces) {
  uint8_t body[kInputBodyRev1];
  body[0] = pin;
  body[1] = level;
  put_u32(body + 2, micros());
  put_u32(body + 6, clock_issued());
  body[10] = KMILA_VARIANT_DEBUG ? bounces : 0;
  send(kInput, tx_seq++, body, sizeof body);
}

// ---- Board clock ----

void clock_tick(void*) {
  const uint32_t now = micros();
  portENTER_CRITICAL(&shared);
  const uint8_t level = board_clock.on_half_period(now);
  portEXIT_CRITICAL(&shared);
  if (clock_echo != kNoPin) digitalWrite(clock_echo, level);
}

void IRAM_ATTR clock_pin_isr() {
  portENTER_CRITICAL_ISR(&shared);
  board_clock.on_pin_edge();
  portEXIT_CRITICAL_ISR(&shared);
}

void report_clock(bool force) {
  if (!clock_running && !force) return;  // the common case when idle: no lock taken on every loop()
  const uint32_t now = micros();
  portENTER_CRITICAL(&shared);
  const bool running = board_clock.running();
  const ClockCounters c = board_clock.counters(now);
  portEXIT_CRITICAL(&shared);
  if (!running && !force) return;
  const uint32_t since = now - last_clock_report_us;
  const bool changed = c.issued != last_reported_issued;
  const uint32_t unannounced = c.issued - last_reported_issued;  // 0xFFFFFFFF before the first: counts as many
  const uint32_t half_window = board_clock.window() / 2 > 0 ? board_clock.window() / 2 : 1;
  const bool due = changed ? (unannounced >= half_window || since >= kClockReportMinUs) : since >= kClockHeartbeatUs;
  if (!force && !due) return;
  uint8_t body[kClockBody];
  put_u32(body, c.issued);
  put_u32(body + 4, now);
  put_u32(body + 8, c.waits);
  put_u32(body + 12, c.waited_us);
  put_u32(body + 16, c.lost);
  put_u32(body + 20, board_clock.source() == kClockFromTimer ? clock_half_us : 0);
  send(kClock, tx_seq++, body, sizeof body);
  last_reported_issued = c.issued;
  last_clock_report_us = now;
}

void release_pin_to_input(uint8_t pin) { pinMode(pin, INPUT); }

void clock_stop() {
  portENTER_CRITICAL(&shared);
  const bool running = board_clock.running();
  const ClockSource source = board_clock.source();
  portEXIT_CRITICAL(&shared);
  if (!running) return;
  if (source == kClockFromTimer) {
    esp_err_t err = esp_timer_stop(clock_timer);
    if (err != ESP_OK && err != ESP_ERR_INVALID_STATE)
      DEBUG_LOG(2, "clock: esp_timer_stop failed (%s)", esp_err_to_name(err));
  } else if (clock_debounce_us == 0) {
    detachInterrupt(clock_pin);
  }
  portENTER_CRITICAL(&shared);
  board_clock.stop(micros());
  clock_running = false;
  portEXIT_CRITICAL(&shared);
  owners.release_all_of(kOwnerClock, release_pin_to_input);
  clock_pin = clock_echo = kNoPin;
}

void clock_start(const Frame& f) {
  if (f.body_len != kClockStartBody) return ack(f.seq, kBadLength);
  if (board_clock.running()) return ack(f.seq, kClockRunning);
  const uint8_t source = f.body[0];
  const uint32_t milli_hz = get_u32(f.body + 1);
  const uint8_t pin = f.body[5], edge = f.body[6], pull = f.body[7];
  const uint32_t debounce_us = get_u32(f.body + 8), window = get_u32(f.body + 12);
  const uint8_t echo = f.body[16];
  if (window == 0 || source > kClockFromPin) return ack(f.seq, kBadArgument);
  if (echo != kNoPin) {
    if (echo >= kMaxPin || !IN(kOutputPins, echo)) return ack(f.seq, kPinNotAllowed);
    if (!owners.available(echo, kOwnerClock)) return ack(f.seq, kPinInUse);
  }
  uint32_t half = 0;
  if (source == kClockFromTimer) {
    if (clock_timer == nullptr) return ack(f.seq, kNotSupported);
    half = BoardClock::half_period_us(milli_hz);
    if (half == 0) {
      DEBUG_LOG(2, "clock: %lu mHz is outside %lu..%lu mHz", (unsigned long)milli_hz,
                (unsigned long)BoardClock::kMinMilliHz, (unsigned long)BoardClock::kMaxMilliHz);
      return ack(f.seq, kBadFrequency);
    }
  } else {
    if (edge > 1 || pull > kModeInputPullDown) return ack(f.seq, kBadArgument);
    if (!pin_allowed(pin, pull)) return ack(f.seq, kPinNotAllowed);
    if (pin == echo || !owners.available(pin, kOwnerClock)) return ack(f.seq, kPinInUse);
  }

  if (echo != kNoPin) {
    owners.claim(echo, kOwnerClock);
    digitalWrite(echo, LOW);  // the level first, then the driver: no glitch
    pinMode(echo, OUTPUT);
  }
  clock_echo = echo;
  clock_half_us = half;
  const uint32_t now = micros();
  portENTER_CRITICAL(&shared);
  board_clock.start(ClockSource(source), window, now);
  portEXIT_CRITICAL(&shared);
  clock_running = true;
  if (source == kClockFromTimer) {
    esp_err_t err = esp_timer_start_periodic(clock_timer, half);
    if (err != ESP_OK) {
      DEBUG_LOG(2, "clock: esp_timer_start_periodic(%lu us) failed (%s)", (unsigned long)half, esp_err_to_name(err));
      clock_stop();
      return ack(f.seq, kBadFrequency);
    }
  } else {
    owners.claim(pin, kOwnerClock);
    pinMode(pin, arduino_input_mode(pull));
    clock_pin = pin;
    clock_falling = edge == 1;
    clock_debounce_us = debounce_us;
    if (debounce_us == 0)
      attachInterrupt(pin, clock_pin_isr, clock_falling ? FALLING : RISING);
    else
      clock_pin_debouncer.reset(uint8_t(digitalRead(pin)), now, debounce_us);
  }
  ack(f.seq, kOk);
  last_reported_issued = 0xFFFFFFFFu;
  report_clock(true);
  DEBUG_LOG(1, "clock: %s, window %lu cycle(s)", source == kClockFromTimer ? "timer" : "pin", (unsigned long)window);
}

void clock_done(const Frame& f) {
  if (f.body_len != 4) return ack(f.seq, kBadLength);
  portENTER_CRITICAL(&shared);
  const bool running = board_clock.running();
  const bool waiting = board_clock.waiting();
  portEXIT_CRITICAL(&shared);
  if (!running) {
    DEBUG_LOG(1, "clock: CLOCK_DONE with the clock stopped; ignored");
    return;
  }
  const bool timer = board_clock.source() == kClockFromTimer;
  // A waiting timer only ticks without effect: stop it, so the waited cycle starts a full half period.
  if (waiting && timer) esp_timer_stop(clock_timer);
  bool issued_now = false;
  portENTER_CRITICAL(&shared);
  const AckStatus status = board_clock.on_done(get_u32(f.body), micros(), &issued_now);
  portEXIT_CRITICAL(&shared);
  if (waiting && timer) {
    if (issued_now && clock_echo != kNoPin) digitalWrite(clock_echo, HIGH);
    esp_err_t err = esp_timer_start_periodic(clock_timer, clock_half_us);
    if (err != ESP_OK) DEBUG_LOG(2, "clock: restarting the timer failed (%s)", esp_err_to_name(err));
  }
  if (status != kOk) {
    DEBUG_LOG(2, "clock: the host says it applied %lu cycles; the board issued %lu", (unsigned long)get_u32(f.body),
              (unsigned long)clock_issued());
    ack(f.seq, status);
  }
}

// A clock pin with a debounce (a button): polled here, like the inputs.
void poll_clock_pin() {
  if (clock_pin == kNoPin || clock_debounce_us == 0) return;
  if (!clock_pin_debouncer.feed(uint8_t(digitalRead(clock_pin)), micros())) return;
  const uint8_t level = clock_pin_debouncer.level();
  if (clock_echo != kNoPin) digitalWrite(clock_echo, level);
  if (level != (clock_falling ? 0 : 1)) return;
  portENTER_CRITICAL(&shared);
  board_clock.on_pin_edge();
  portEXIT_CRITICAL(&shared);
}

// ---- Displays ----

void display_tick(void* arg) {
  DisplaySlot& s = displays[reinterpret_cast<intptr_t>(arg)];
  const uint8_t on = s.display.scan(board_pins);
  if (!s.trace) return;
  if (on == 0) {
    s.collecting = true;
    s.round_len = 0;
    s.round_t = micros();
  }
  if (!s.collecting) return;
  s.display.sample(board_pins, &s.round[s.round_len][0], &s.round[s.round_len][1]);
  if (++s.round_len < s.display.wiring().digits) return;
  s.collecting = false;
  const uint32_t ms = millis();
  portENTER_CRITICAL(&shared);
  if (!s.trace_ready && ms - s.last_trace_ms >= kTraceEveryMs) {
    memcpy(s.trace_out, s.round, sizeof s.round);
    s.trace_n = s.round_len;
    s.trace_t = s.round_t;
    s.trace_ready = true;
    s.last_trace_ms = ms;
  }
  portEXIT_CRITICAL(&shared);
}

void display_release(uint8_t id) {
  DisplaySlot& s = displays[id];
  if (s.timer != nullptr) {
    esp_err_t err = esp_timer_stop(s.timer);
    if (err != ESP_OK && err != ESP_ERR_INVALID_STATE)
      DEBUG_LOG(2, "display %u: esp_timer_stop failed (%s)", id, esp_err_to_name(err));
  }
  s.display.release();
  s.trace = false;
  owners.release_all_of(uint8_t(kOwnerDisplay0 + id), release_pin_to_input);
}

void display_config(const Frame& f) {
  if (f.body_len < 13) return ack(f.seq, kBadLength);
  const uint8_t id = f.body[0], digits = f.body[1];
  if (digits == 0 || digits > SevenSegDisplay::kMaxDigits) return ack(f.seq, kBadArgument);
  if (f.body_len != 13 + digits) return ack(f.seq, kBadLength);
  if (id >= kMaxDisplays) return ack(f.seq, kBadArgument);
  DisplayWiring w{};
  w.digits = digits;
  w.flags = f.body[2];
  w.refresh_hz = uint16_t(f.body[3] | f.body[4] << 8);
  memcpy(w.seg_pins, f.body + 5, 8);
  memset(w.digit_pins, kNoPin, sizeof w.digit_pins);
  memcpy(w.digit_pins, f.body + 13, digits);
  const AckStatus shape = SevenSegDisplay::check(w);
  if (shape != kOk) return ack(f.seq, shape);
  if ((w.flags & kTrace) && !KMILA_VARIANT_DEBUG) return ack(f.seq, kNotSupported);
  const uint8_t who = uint8_t(kOwnerDisplay0 + id);
  uint8_t used[16];
  uint8_t n = 0;
  for (int i = 0; i < 8 + digits; i++) {
    const uint8_t pin = i < 8 ? w.seg_pins[i] : w.digit_pins[i - 8];
    if (pin == kNoPin) continue;
    if (pin >= kMaxPin || !IN(kOutputPins, pin)) return ack(f.seq, kPinNotAllowed);
    if (!owners.available(pin, who) || in_list(used, n, pin)) return ack(f.seq, kPinInUse);
    used[n++] = pin;
  }
  DisplaySlot& s = displays[id];
  display_release(id);  // the same id again replaces it
  for (uint8_t i = 0; i < n; i++) owners.claim(used[i], who);
  s.display.configure(w, board_pins);  // every pin off, before its driver is enabled
  for (uint8_t i = 0; i < n; i++) {
    pinMode(used[i], OUTPUT);
    if (w.flags & kTrace) gpio_set_direction(gpio_num_t(used[i]), GPIO_MODE_INPUT_OUTPUT);  // to read the pad back
  }
  s.trace = (w.flags & kTrace) != 0;
  s.collecting = false;
  s.trace_ready = false;
  if (s.timer == nullptr) {
    esp_timer_create_args_t args = {};
    args.callback = display_tick;
    args.arg = reinterpret_cast<void*>(intptr_t(id));
    args.dispatch_method = ESP_TIMER_TASK;
    args.name = "kmila-display";
    esp_err_t err = esp_timer_create(&args, &s.timer);
    if (err != ESP_OK) {
      DEBUG_LOG(2, "display %u: esp_timer_create failed (%s)", id, esp_err_to_name(err));
      s.timer = nullptr;
      display_release(id);
      return ack(f.seq, kNotSupported);
    }
  }
  esp_err_t err = esp_timer_start_periodic(s.timer, s.display.slot_us());
  if (err != ESP_OK) {
    DEBUG_LOG(2, "display %u: esp_timer_start_periodic(%lu us) failed (%s)", id, (unsigned long)s.display.slot_us(),
              esp_err_to_name(err));
    display_release(id);
    return ack(f.seq, kBadArgument);
  }
  ack(f.seq, kOk);
  DEBUG_LOG(1, "display %u: %u digit(s), %u Hz, slot %lu us, flags 0x%02x", id, digits, w.refresh_hz,
            (unsigned long)s.display.slot_us(), w.flags);
}

bool display_ready(uint8_t id) { return id < kMaxDisplays && displays[id].display.configured(); }

void display_digits(const Frame& f) {
  if (f.body_len < 3 || f.body_len != 3 + f.body[2]) return ack(f.seq, kBadLength);
  if (!display_ready(f.body[0]) || !displays[f.body[0]].display.set_digits(f.body[1], f.body[2], f.body + 3))
    return ack(f.seq, kBadArgument);
}

void display_feed(const Frame& f) {
  if (f.body_len < 2 || f.body[1] == 0 || f.body_len != 2 + 2 * f.body[1]) return ack(f.seq, kBadLength);
  if (!display_ready(f.body[0])) return ack(f.seq, kBadArgument);
  SevenSegDisplay& d = displays[f.body[0]].display;
  for (uint8_t i = 0; i < f.body[1]; i++) d.feed(f.body[2 + 2 * i], f.body[3 + 2 * i]);
}

void send_traces() {
  for (uint8_t id = 0; id < kMaxDisplays; id++) {
    DisplaySlot& s = displays[id];
    if (!s.trace_ready) continue;  // the common case: no lock taken on every loop()
    uint8_t body[10 + 2 * SevenSegDisplay::kMaxDigits];
    portENTER_CRITICAL(&shared);
    const bool ready = s.trace_ready;
    const uint8_t n = s.trace_n;
    if (ready) {
      put_u32(body + 1, s.trace_t);
      memcpy(body + 10, s.trace_out, 2 * n);
      s.trace_ready = false;
    }
    portEXIT_CRITICAL(&shared);
    if (!ready) continue;
    body[0] = id;
    put_u32(body + 5, s.display.slot_us());
    body[9] = n;
    send(kDisplayTrace, tx_seq++, body, uint8_t(10 + 2 * n));
  }
}

// ---- Pins and session ----

void release_all() {
  clock_stop();
  for (uint8_t id = 0; id < kMaxDisplays; id++) display_release(id);
  owners.release_all_of(kOwnerBinding, release_pin_to_input);
  memset(mode_of, 0xFF, sizeof mode_of);
}

void hello(const Frame& f) {
  const size_t id_len = strlen(KMILA_BOARD_ID);
  uint8_t body[6 + 32 + 11];
  body[0] = kProtocolVersion;
  body[1] = KMILA_FW_MAJOR;
  body[2] = KMILA_FW_MINOR;
  body[3] = KMILA_FW_PATCH;
  body[4] = KMILA_VARIANT_DEBUG ? 1 : 0;
  body[5] = uint8_t(id_len);
  memcpy(body + 6, KMILA_BOARD_ID, id_len);
  uint8_t* caps = body + 6 + id_len;
  caps[0] = uint8_t((clock_timer ? kCapClockTimer : 0) | kCapClockPin | kCapDisplay | (KMILA_VARIANT_DEBUG ? kCapDisplayTrace : 0));
  put_u32(caps + 1, BoardClock::kMinMilliHz);
  put_u32(caps + 5, BoardClock::kMaxMilliHz);
  caps[9] = kMaxDisplays;
  caps[10] = SevenSegDisplay::kMaxDigits;
  send(kHelloReply, f.seq, body, uint8_t(6 + id_len + 11));
  session = true;
  DEBUG_LOG(1, "hello: protocol v%u from host", f.body_len ? f.body[0] : 0);
}

void config_pin(const Frame& f) {
  if (f.body_len != 3) return ack(f.seq, kBadLength);
  const uint8_t pin = f.body[0], mode = f.body[1], level = f.body[2];
  if (mode > kModeOutput || level > 1) return ack(f.seq, kBadArgument);
  if (!pin_allowed(pin, mode)) {
    DEBUG_LOG(2, "pin %u refused for mode %u (reserved, nonexistent or without that capability)", pin, mode);
    return ack(f.seq, kPinNotAllowed);
  }
  if (!owners.available(pin, kOwnerBinding)) {
    DEBUG_LOG(2, "pin %u is used by the clock or a display", pin);
    return ack(f.seq, kPinInUse);
  }
  owners.claim(pin, kOwnerBinding);
  if (mode == kModeOutput) {
    digitalWrite(pin, level);  // set the level before enabling the driver: no glitch
    pinMode(pin, OUTPUT);
  } else {
    pinMode(pin, arduino_input_mode(mode));
  }
  mode_of[pin] = mode;
  ack(f.seq, kOk);
  if (mode != kModeOutput) {
    delayMicroseconds(50);  // let the pull settle before the first read
    const uint8_t now_level = uint8_t(digitalRead(pin));
    input_of[pin].reset(now_level, micros(), kInputDebounceUs);
    send_input(pin, now_level, 0);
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
  // Without a session (after a restart or a timeout) only HELLO is accepted, PING included: a host that only pings
  // learns at once that the board restarted and forgot its configuration.
  if (!session && f.type != kHello) {
    DEBUG_LOG(2, "message 0x%02x without a session (send HELLO first)", f.type);
    return ack(f.seq, kNoSession);
  }
  switch (f.type) {
    case kHello: return hello(f);
    case kConfigPin: return config_pin(f);
    case kWrite: return write_pins(f);
    case kReset:
      release_all();
      DEBUG_LOG(1, "reset: every pin is an input, the clock stopped, the displays off");
      return ack(f.seq, kOk);
    case kPing: return send(kPong, f.seq, nullptr, 0);
    case kClockStart: return clock_start(f);
    case kClockDone: return clock_done(f);
    case kClockStop:
      clock_stop();
      report_clock(true);  // the final counters before the ACK: the host has them when the ACK arrives
      return ack(f.seq, kOk);
    case kDisplayConfig: return display_config(f);
    case kDisplayDigits: return display_digits(f);
    case kDisplayFeed: return display_feed(f);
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
  const uint32_t now = micros();
  for (uint8_t pin = 0; pin < kMaxPin; pin++) {
    const uint8_t mode = mode_of[pin];
    if (mode > kModeInputPullDown) continue;  // unconfigured or an output
    if (!input_of[pin].feed(uint8_t(digitalRead(pin)), now)) continue;
#if KMILA_VARIANT_DEBUG
    edges++;
#endif
    send_input(pin, input_of[pin].level(), input_of[pin].bounces());
  }
}

}  // namespace

void setup() {
  memset(mode_of, 0xFF, sizeof mode_of);
  // 1 KiB of receive buffer (Arduino's default is 256 B): the PC sends many WRITEs in one USB transfer.
  Serial.setRxBufferSize(1024);
  Serial.begin(KMILA_BAUD);
  esp_timer_create_args_t args = {};
  args.callback = clock_tick;
  args.dispatch_method = ESP_TIMER_TASK;
  args.name = "kmila-clock";
  if (esp_timer_create(&args, &clock_timer) != ESP_OK) clock_timer = nullptr;  // the hello then omits the timer clock
}

void loop() {
  read_serial();
  if (session && millis() - last_frame_ms > kSessionTimeoutMs) {
    release_all();
    session = false;
    DEBUG_LOG(2, "no frame from Kmila for %lu ms: every pin back to input, clock stopped, displays off",
              (unsigned long)kSessionTimeoutMs);
  }
  scan_inputs();
  poll_clock_pin();
  report_clock(false);
  send_traces();
#if KMILA_VARIANT_DEBUG
  if (session && millis() - last_stats_ms >= kStatsEveryMs) {
    last_stats_ms = millis();
    send_stats();
  }
#endif
}
