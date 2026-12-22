// KmilaHardware bridge firmware (M-Puente, docs/ARQUITECTURA.md): the board is Kmila's hands and eyes, over USB or
// Wi-Fi, and since revision 3 also runs a design of its own (M-FPGA-placa, fpga.cpp). Protocol v0, revision 3:
// docs/PROTOCOLO.md. This file holds the session (one link at a time) and sends each
// order to its handler; the other files are listed in bridge.h.
// Variants: KMILA_VARIANT_DEBUG=1 (LOG/STATS, 5 ms debounce with bounce counts, display traces, WIFI_DROP) or 0 (raw:
// no watchers).
#include "bridge.h"

#include <Preferences.h>
#include <esp_system.h>

namespace bridge {

Counters counters;
SessionGate gate;

namespace {

const char* restart_reason(esp_reset_reason_t why);

// Restarts nobody asked for (a crash, a watchdog, a brownout), counted in the NVS at the next start with the last one's
// cause: the hello's LOG says them, so a board that went silent for a few seconds tells a restart from a lost network,
// even after a later restart by EN (which on the ESP32 is a power-on and clears the RTC memory).
uint32_t crashes = 0;
esp_reset_reason_t last_crash = ESP_RST_UNKNOWN;

bool unexpected(esp_reset_reason_t why) {
  return why == ESP_RST_PANIC || why == ESP_RST_INT_WDT || why == ESP_RST_TASK_WDT || why == ESP_RST_WDT ||
         why == ESP_RST_BROWNOUT;
}

void count_crash() {
  Preferences nvs;
  if (!nvs.begin("kmila", false)) return;  // wifi_begin says so in its LOG: the NVS keeps nothing then
  crashes = nvs.isKey("crashes") ? nvs.getUInt("crashes", 0) : 0;
  last_crash = nvs.isKey("crash_why") ? esp_reset_reason_t(nvs.getUChar("crash_why", 0)) : ESP_RST_UNKNOWN;
  if (unexpected(esp_reset_reason())) {
    crashes++;
    last_crash = esp_reset_reason();
    nvs.putUInt("crashes", crashes);
    nvs.putUChar("crash_why", uint8_t(last_crash));
  }
  nvs.end();
}

// A pass of loop() this long or more is logged with the part that held it.
constexpr uint32_t kSlowPassMs = 500;

#if KMILA_VARIANT_DEBUG
constexpr uint32_t kStatsEveryMs = 5000;
uint32_t last_stats_ms = 0;

void send_stats() {
  uint8_t body[24];
  put_u32(body, counters.frames_ok);
  put_u32(body + 4, counters.frames_bad_crc);
  put_u32(body + 8, counters.writes);
  put_u32(body + 12, counters.edges);
  put_u32(body + 16, counters.bad_tags);
  put_u32(body + 20, counters.reconnects);
  send(kStats, next_seq(), body, sizeof body);
}
#endif

void hello(Link link, const Frame& f) {
  // Opening the port no longer restarts the board (SerialLink drops RTS before DTR), so a USB hello may find the session
  // of a host that died without BYE, within its 3 s (USB): the new session starts from scratch, as after a restart.
  if (link == kUsb && gate.owner() == kUsb) {
    release_all();
    DEBUG_LOG(1, "a new hello on USB: the previous session's pins, clock and displays released");
  }
  const uint8_t state = gate.hello_state(link, link_authenticated(link));
  const size_t id_len = strlen(KMILA_BOARD_ID);
  uint8_t body[6 + 32 + 11 + 5 + kNonceBytes];
  body[0] = kProtocolVersion;
  body[1] = KMILA_FW_MAJOR;
  body[2] = KMILA_FW_MINOR;
  body[3] = KMILA_FW_PATCH;
  body[4] = KMILA_VARIANT_DEBUG ? 1 : 0;
  body[5] = uint8_t(id_len);
  memcpy(body + 6, KMILA_BOARD_ID, id_len);
  size_t n = 6 + id_len;
  put_caps(body + n);
  n += 11;
  put_u32(body + n, kMaxBaud);
  body[n + 4] = state;
  n += 5;
  if (state & kLinkNeedsAuth) {
    memcpy(body + n, new_challenge(link), kNonceBytes);
    n += kNonceBytes;
  }
  send(kHelloReply, f.seq, body, uint8_t(n));
  // Over USB the hello opens the session; over TCP only AUTH does.
  if (link == kUsb && !(state & kLinkBusy)) gate.take(kUsb, millis());
  DEBUG_LOG(1, "hello on %s: protocol v%u from host%s; up %lu s, last restart: %s; restarts nobody asked for: %lu%s%s",
            link == kUsb ? "USB" : "TCP", f.body_len ? f.body[0] : 0,
            state & kLinkBusy ? " (busy: another link has the session)" : "", (unsigned long)(millis() / 1000),
            restart_reason(esp_reset_reason()), (unsigned long)crashes, crashes ? ", the last by " : "",
            crashes ? restart_reason(last_crash) : "");
}

// Why the chip started, for the hello's LOG: a restart nobody asked for (a crash, a watchdog, a brownout) shows up
// here the next time a PC says hello.
[[maybe_unused]] const char* restart_reason(esp_reset_reason_t why) {
  switch (why) {
    case ESP_RST_POWERON: return "power on";
    case ESP_RST_EXT: return "the reset pin (EN)";
    case ESP_RST_SW: return "the firmware asked for it";
    case ESP_RST_PANIC: return "a crash (panic)";
    case ESP_RST_INT_WDT: return "the interrupt watchdog";
    case ESP_RST_TASK_WDT: return "the task watchdog";
    case ESP_RST_WDT: return "a watchdog";
    case ESP_RST_DEEPSLEEP: return "waking from deep sleep";
    case ESP_RST_BROWNOUT: return "a brownout (the supply dipped)";
    case ESP_RST_SDIO: return "SDIO";
    default: return "unknown";
  }
}

[[maybe_unused]] const char* link_name(Link link) { return link == kUsb ? "USB" : "Wi-Fi"; }

// The bridge's orders that take pins: while the FPGA on the board runs, its pins are the design's (FPGA_RUNNING).
bool takes_pins(uint8_t type) {
  switch (type) {
    case kConfigPin:
    case kWrite:
    case kClockStart:
    case kDisplayConfig:
    case kDisplayDigits:
    case kDisplayFeed: return true;
    default: return false;
  }
}

}  // namespace

void end_session(const char* why) {
  if (!gate.open()) return;
  const Link owner = gate.owner();
  release_all();
  gate.end();
  if (is_tcp(owner)) {
    close_link(owner);
    wifi_session(false);
  } else {
    usb_default_baud();
  }
  DEBUG_LOG(2, "session over %s ended (%s): %s, clock stopped, displays off", link_name(owner), why,
            fpga_running() ? "the bridge's pins back to input (the FPGA on the board keeps running with its own)"
                           : "every pin back to input");
}

void handle(Link link, const Frame& f) {
  const AckStatus admitted = gate.admit(link, link_authenticated(link), f.type);
  if (admitted != kOk) {
    // Without a session (after a restart or a timeout) only HELLO is accepted, PING included: a host that only pings
    // learns at once that the board restarted and forgot its configuration.
    DEBUG_LOG(2, "message 0x%02x on %s refused with status %u", f.type, link_name(link), admitted);
    ack(f.seq, admitted);
    if (f.type == kAuth && admitted == kBusy) close_link(link);
    return;
  }
  if (gate.owner() == link) gate.touch(millis());
  if (fpga_running() && takes_pins(f.type)) {
    DEBUG_LOG(2, "message 0x%02x refused: the FPGA on the board is running (fpga stop first)", f.type);
    return ack(f.seq, kFpgaRunning);
  }
  switch (f.type) {
    case kHello: return hello(link, f);
    case kConfigPin: return config_pin(f);
    case kWrite: return write_pins(f);
    case kReset:
      release_all();
      DEBUG_LOG(1, "reset: %s, the clock stopped, the displays off",
                fpga_running() ? "the bridge's pins are inputs (the FPGA on the board keeps its own)" : "every pin is an input");
      return ack(f.seq, kOk);
    case kPing: return send(kPong, f.seq, nullptr, 0);
    case kClockStart: return clock_start(f);
    case kClockDone: return clock_done(f);
    case kClockStop: return clock_stop_and_report(f);
    case kDisplayConfig: return display_config(f);
    case kDisplayDigits: return display_digits(f);
    case kDisplayFeed: return display_feed(f);
    case kWifiScan: return wifi_scan(f);
    case kWifiConfig: return wifi_config(f);
    case kWifiStatus: return wifi_status(f);
    case kWifiForget: return wifi_forget(f);
    case kPair: return pair(f);
    case kUnpair: return unpair(f);
    case kAuth: return auth(link, f);
    case kSetBaud: return set_baud(f);
    case kWifiDrop: return wifi_drop(f);
    case kFpgaLoadBegin:
    case kFpgaLoad:
    case kFpgaLoadEnd:
    case kFpgaRun:
    case kFpgaStop:
    case kFpgaStatus:
    case kFpgaAutorun:
    case kFpgaErase:
    case kFpgaWatch:
    case kFpgaRecordRead: return fpga_handle(f);
    case kBye:
      ack(f.seq, kOk);
      return end_session("the host said goodbye");
    default:
      DEBUG_LOG(2, "unknown message type 0x%02x", f.type);
      return ack(f.seq, kUnknownType);
  }
}

}  // namespace bridge

using namespace bridge;

void setup() {
  count_crash();
  io_begin();
  links_begin();
  fpga_begin();  // after the links: a failed autorun may log
  wifi_begin();
}

void loop() {
  static uint32_t last_end = millis();
  const uint32_t t0 = millis();
  // The loop not run for this long: another task on its core (the FPGA's) kept it out.
  if (t0 - last_end >= kSlowPassMs)
    DEBUG_LOG(2, "the bridge's loop did not run for %lu ms (a task on its core kept it out): frames waited meanwhile",
              (unsigned long)(t0 - last_end));
  links_poll();
  if (gate.expired(millis(), is_tcp(gate.owner()) ? kWifiSessionTimeoutMs : kSessionTimeoutMs))
    end_session(is_tcp(gate.owner()) ? "no frame from Kmila for 15 s over Wi-Fi" : "no frame from Kmila for 3 s");
  links_loop();
  [[maybe_unused]] const uint32_t t1 = millis();
  wifi_loop();
  [[maybe_unused]] const uint32_t t2 = millis();
  io_loop();
  [[maybe_unused]] const uint32_t t3 = millis();
  fpga_loop();
  const uint32_t t4 = last_end = millis();
  // A pass this long leaves every frame waiting (at 3 s the USB session ends): said with the part that held it, so a late
  // answer or an ended session has its cause in the log.
  if (t4 - t0 >= kSlowPassMs)
    DEBUG_LOG(2, "the bridge's loop was held %lu ms (links %lu, Wi-Fi %lu, pins %lu, FPGA %lu): frames waited meanwhile",
              (unsigned long)(t4 - t0), (unsigned long)(t1 - t0), (unsigned long)(t2 - t1), (unsigned long)(t3 - t2),
              (unsigned long)(t4 - t3));
#if KMILA_VARIANT_DEBUG
  if (gate.open() && millis() - last_stats_ms >= kStatsEveryMs) {
    last_stats_ms = millis();
    send_stats();
  }
#endif
}
