// Pins, the board clock and the 7-segment displays (revisions 0 and 1; docs/PROTOCOLO.md): the part of the bridge
// that is Kmila's hands and eyes. It keeps no design: Kmila runs the HDL and says which pins to drive; the board
// reports its inputs. The FPGA on the board (fpga.cpp) takes its pins through the same rules and owners. It wires lib/kmila_{clock,display,inputs,pins} to the ESP32's timers, interrupts and pads.
#include <driver/gpio.h>
#include <driver/gptimer.h>
#include <freertos/FreeRTOS.h>
#include <freertos/task.h>

#include "bridge.h"
#include "kmila_clock.h"
#include "kmila_debounce.h"
#include "kmila_display.h"
#include "kmila_pins.h"

namespace bridge {

namespace {

constexpr uint8_t kMaxPin = PinOwners::kPins;
constexpr uint8_t kMaxDisplays = 2;
// CLOCK announcements: at once when half the window is unannounced (a slow clock: every cycle), else at most one every
// 20 ms (the link stays free for the outputs: one CLOCK is ~30 bytes on the wire), and one every 500 ms anyway.
constexpr uint32_t kClockReportMinUs = 20000;
constexpr uint32_t kClockHeartbeatUs = 500000;
constexpr uint32_t kTraceEveryMs = 200;

// Guards what the tick task, the pin interrupt and the loop share: the clock and the display traces.
portMUX_TYPE shared = portMUX_INITIALIZER_UNLOCKED;

// The pins as the display driver sees them: digitalWrite, and the pad's real level (needs the input path enabled).
struct BoardPins : PinIo {
  void write(uint8_t pin, uint8_t level) override { digitalWrite(pin, level ? HIGH : LOW); }
  uint8_t read(uint8_t pin) override { return uint8_t(gpio_get_level(gpio_num_t(pin))); }
} board_pins;

PinOwners owners;
uint8_t mode_of[kMaxPin];  // PinMode of a CONFIG_PIN binding
Debouncer input_of[kMaxPin];

// Board clock.
BoardClock board_clock;
bool clock_running = false;  // mirror of board_clock.running(), written only by loop()'s handlers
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
  bool trace = false;
  bool collecting = false;
  uint8_t round_len = 0;
  uint8_t round[SevenSegDisplay::kMaxDigits][2];
  uint32_t round_t = 0;
  // Written by the tick task, read by the loop (under `shared`).
  volatile bool trace_ready = false;  // peeked without the lock by loop(); set and cleared under it
  uint8_t trace_n = 0;
  uint8_t trace_out[SevenSegDisplay::kMaxDigits][2];
  uint32_t trace_t = 0;
  uint32_t last_trace_ms = 0;
};
DisplaySlot displays[kMaxDisplays];

// The bridge's timers: the board clock's half periods and each display's scan. A GPTimer alarm only counts the tick
// and wakes io_task on core 1, which does the work. esp_timer ran it in its own task on core 0, shared with the Wi-Fi
// and mDNS, which held it up to 5 s while the board joined its network (HW-E5; the FPGA's clock moved the same way).
// io_task outranks loopTask on core 1, so a handler that stops a timer never runs while a tick is half done.
enum TickSource : uint8_t { kTickClock = 0, kTickDisplay0 = 1, kTickSources = 1 + kMaxDisplays };
constexpr UBaseType_t kIoTaskPriority = 3;  // above loopTask (1) and the FPGA's task (2), which never runs with these
constexpr uint32_t kIoTaskStack = 3072;
gptimer_handle_t tick_timer[kTickSources] = {};
uint32_t ticks_pending[kTickSources] = {};  // under ticks_lock: a tick is never lost if io_task runs late
portMUX_TYPE ticks_lock = portMUX_INITIALIZER_UNLOCKED;
TaskHandle_t io_task = nullptr;

bool IRAM_ATTR on_tick(gptimer_handle_t, const gptimer_alarm_event_data_t*, void* source) {
  portENTER_CRITICAL_ISR(&ticks_lock);
  ticks_pending[reinterpret_cast<intptr_t>(source)]++;
  portEXIT_CRITICAL_ISR(&ticks_lock);
  BaseType_t woken = pdFALSE;
  vTaskNotifyGiveFromISR(io_task, &woken);
  return woken == pdTRUE;
}

// The source's timer, made the first time (here, on core 1: its interrupt is allocated on the core that registers it).
bool tick_create(uint8_t source) {
  if (tick_timer[source]) return true;
  gptimer_config_t config = {};
  config.clk_src = GPTIMER_CLK_SRC_DEFAULT;
  config.direction = GPTIMER_COUNT_UP;
  config.resolution_hz = 1000000;
  gptimer_event_callbacks_t on_alarm = {};
  on_alarm.on_alarm = on_tick;
  gptimer_handle_t t = nullptr;
  esp_err_t err = gptimer_new_timer(&config, &t);
  if (err == ESP_OK) err = gptimer_register_event_callbacks(t, &on_alarm, reinterpret_cast<void*>(intptr_t(source)));
  if (err == ESP_OK) err = gptimer_enable(t);
  if (err != ESP_OK) {
    DEBUG_LOG(2, "timer %u: no GPTimer (%s); the ESP32 has 4 and the FPGA keeps one", source, esp_err_to_name(err));
    if (t) gptimer_del_timer(t);
    return false;
  }
  tick_timer[source] = t;
  return true;
}

// Ticks every `period_us`, the first one a full period from now. kOk, NOT_SUPPORTED (no timer free) or BAD_ARGUMENT.
AckStatus tick_start(uint8_t source, uint32_t period_us) {
  if (!tick_create(source)) return kNotSupported;
  gptimer_alarm_config_t alarm = {};
  alarm.alarm_count = period_us;
  alarm.reload_count = 0;
  alarm.flags.auto_reload_on_alarm = true;
  esp_err_t err = gptimer_set_raw_count(tick_timer[source], 0);
  if (err == ESP_OK) err = gptimer_set_alarm_action(tick_timer[source], &alarm);
  if (err == ESP_OK) err = gptimer_start(tick_timer[source]);
  if (err != ESP_OK) {
    DEBUG_LOG(2, "timer %u: starting it every %lu us failed (%s)", source, (unsigned long)period_us, esp_err_to_name(err));
    return kBadArgument;
  }
  return kOk;
}

// Stops the source's ticks, the counted ones included.
void tick_stop(uint8_t source) {
  if (tick_timer[source]) {
    const esp_err_t err = gptimer_stop(tick_timer[source]);
    if (err != ESP_OK && err != ESP_ERR_INVALID_STATE)
      DEBUG_LOG(2, "timer %u: gptimer_stop failed (%s); it may still tick", source, esp_err_to_name(err));
  }
  portENTER_CRITICAL(&ticks_lock);
  ticks_pending[source] = 0;
  portEXIT_CRITICAL(&ticks_lock);
}

bool in_list(const uint8_t* list, size_t n, uint8_t pin) {
  for (size_t i = 0; i < n; i++)
    if (list[i] == pin) return true;
  return false;
}
#define IN(list, pin) in_list(list, sizeof(list), pin)

// The Arduino pin mode of a protocol input mode.
uint8_t arduino_input_mode(uint8_t mode) {
  return mode == kModeInputPullUp ? INPUT_PULLUP : mode == kModeInputPullDown ? INPUT_PULLDOWN : INPUT;
}

}  // namespace

bool pin_allowed(uint8_t pin, uint8_t mode) {
  if (pin >= kMaxPin) return false;
  switch (mode) {
    case kModeOutput: return IN(kOutputPins, pin);
    case kModeInputPullUp: return IN(kPullUpPins, pin);
    case kModeInputPullDown: return IN(kPullDownPins, pin);
    default: return IN(kInputPins, pin);
  }
}

PinOwners& pin_owners() { return owners; }

void set_input_mode(uint8_t pin, uint8_t mode) { pinMode(pin, arduino_input_mode(mode)); }

void release_pin_to_input(uint8_t pin) { pinMode(pin, INPUT); }

namespace {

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
  send(kInput, next_seq(), body, sizeof body);
}

// ---- Board clock ----

void clock_tick() {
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
  send(kClock, next_seq(), body, sizeof body);
  last_reported_issued = c.issued;
  last_clock_report_us = now;
}

void clock_stop() {
  portENTER_CRITICAL(&shared);
  const bool running = board_clock.running();
  const ClockSource source = board_clock.source();
  portEXIT_CRITICAL(&shared);
  if (!running) return;
  if (source == kClockFromTimer) {
    tick_stop(kTickClock);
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

}  // namespace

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
    if (tick_timer[kTickClock] == nullptr) return ack(f.seq, kNotSupported);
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
    if (tick_start(kTickClock, half) != kOk) {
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
  if (waiting && timer) tick_stop(kTickClock);
  bool issued_now = false;
  portENTER_CRITICAL(&shared);
  const AckStatus status = board_clock.on_done(get_u32(f.body), micros(), &issued_now);
  portEXIT_CRITICAL(&shared);
  if (waiting && timer) {
    if (issued_now && clock_echo != kNoPin) digitalWrite(clock_echo, HIGH);
    tick_start(kTickClock, clock_half_us);  // a failure is logged there
  }
  if (status != kOk) {
    DEBUG_LOG(2, "clock: the host says it applied %lu cycles; the board issued %lu", (unsigned long)get_u32(f.body),
              (unsigned long)clock_issued());
    ack(f.seq, status);
  }
}

namespace {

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

void display_tick(uint8_t id) {
  DisplaySlot& s = displays[id];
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
  tick_stop(uint8_t(kTickDisplay0 + id));
  s.display.release();
  s.trace = false;
  owners.release_all_of(uint8_t(kOwnerDisplay0 + id), release_pin_to_input);
}

}  // namespace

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
  const AckStatus started = tick_start(uint8_t(kTickDisplay0 + id), s.display.slot_us());
  if (started != kOk) {
    display_release(id);
    return ack(f.seq, started);
  }
  ack(f.seq, kOk);
  DEBUG_LOG(1, "display %u: %u digit(s), %u Hz, slot %lu us, flags 0x%02x", id, digits, w.refresh_hz,
            (unsigned long)s.display.slot_us(), w.flags);
}

namespace {

// Runs every counted tick, in order of source: the clock's half periods, then each display's scan.
void io_tick_task(void*) {
  for (;;) {
    ulTaskNotifyTake(pdTRUE, portMAX_DELAY);
    for (uint8_t source = 0; source < kTickSources; source++) {
      portENTER_CRITICAL(&ticks_lock);
      uint32_t n = ticks_pending[source];
      ticks_pending[source] = 0;
      portEXIT_CRITICAL(&ticks_lock);
      for (; n > 0; n--) {
        if (source == kTickClock)
          clock_tick();
        else
          display_tick(uint8_t(source - kTickDisplay0));
      }
    }
  }
}

bool display_ready(uint8_t id) { return id < kMaxDisplays && displays[id].display.configured(); }

}  // namespace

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

namespace {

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
    send(kDisplayTrace, next_seq(), body, uint8_t(10 + 2 * n));
  }
}

void scan_inputs() {
  const uint32_t now = micros();
  for (uint8_t pin = 0; pin < kMaxPin; pin++) {
    const uint8_t mode = mode_of[pin];
    if (mode > kModeInputPullDown) continue;  // unconfigured or an output
    if (!input_of[pin].feed(uint8_t(digitalRead(pin)), now)) continue;
    counters.edges++;
    send_input(pin, input_of[pin].level(), input_of[pin].bounces());
  }
}

}  // namespace

void release_all() {
  clock_stop();
  portENTER_CRITICAL(&shared);
  board_clock.clear();  // the next session's INPUTs are stamped from cycle 0 (the board is not restarted between them)
  portEXIT_CRITICAL(&shared);
  for (uint8_t id = 0; id < kMaxDisplays; id++) display_release(id);
  owners.release_all_of(kOwnerBinding, release_pin_to_input);
  memset(mode_of, 0xFF, sizeof mode_of);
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
  counters.writes++;
}

void clock_stop_and_report(const Frame& f) {
  clock_stop();
  report_clock(true);  // the final counters before the ACK: the host has them when the ACK arrives
  ack(f.seq, kOk);
}

void put_caps(uint8_t* caps) {
  caps[0] = uint8_t((tick_timer[kTickClock] ? kCapClockTimer : 0) | kCapClockPin | kCapDisplay | (KMILA_VARIANT_DEBUG ? kCapDisplayTrace : 0) |
                    kCapWifi | kCapAccessPoint | kCapBaudSwitch | (fpga_available() ? kCapFpga : 0));
  put_u32(caps + 1, BoardClock::kMinMilliHz);
  put_u32(caps + 5, BoardClock::kMaxMilliHz);
  caps[9] = kMaxDisplays;
  caps[10] = SevenSegDisplay::kMaxDigits;
}

void io_begin() {
  memset(mode_of, 0xFF, sizeof mode_of);
  // The task first: a timer's interrupt wakes it. Without either, the hello omits the timer clock and displays are
  // NOT_SUPPORTED.
  if (xTaskCreatePinnedToCore(io_tick_task, "kmila-io", kIoTaskStack, nullptr, kIoTaskPriority, &io_task, 1) != pdPASS) {
    io_task = nullptr;
    DEBUG_LOG(2, "io: the tick task could not be created; no timer clock and no displays");
    return;
  }
  tick_create(kTickClock);
}

void io_loop() {
  scan_inputs();
  poll_clock_pin();
  report_clock(false);
  send_traces();
}

}  // namespace bridge
