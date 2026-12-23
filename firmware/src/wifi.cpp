// The board's Wi-Fi (revision 2; docs/PROTOCOLO.md, «Wi-Fi»): it joins a network (station), creates its own (access
// point) or tries the first and falls back to the second (auto). Its settings and the paired PCs live in the NVS; they
// arrive only over USB and the passwords never leave the board. mDNS announces kmila-<name>.local and _kmila._tcp.
// The rules of the settings and the meaning of ESP-IDF's reasons are plain logic in lib/kmila_wifi_cfg.
#include <ESPmDNS.h>
#include <Preferences.h>
#include <WiFi.h>
#include <esp_log.h>
#include <esp_mac.h>

#include "bridge.h"
#include "kmila_wifi_cfg.h"

namespace bridge {

namespace {

// Auto mode: the network must give an address within this time, or the board creates its own network.
constexpr uint32_t kAutoFallbackMs = 20000;
// Joined but no address (DHCP) after this long: counted as «no address» and retried.
constexpr uint32_t kDhcpTimeoutMs = 15000;

Preferences nvs;
WifiSettings settings;
PairingTable pcs;
char host[32] = {};
char own_ssid[33] = {};

uint8_t state = kStateOff;
uint8_t reason = kReasonNone;
uint8_t idf_reason = 0;
bool was_connected = false;
uint8_t attempt = 0;
uint32_t next_try_ms = 0;
uint32_t join_started_ms = 0;
uint32_t mode_started_ms = 0;
bool fell_back = false;  // auto mode created its own network until the next start
bool dropped = false;    // WIFI_DROP (debug): off the network until drop_until_ms
uint32_t drop_until_ms = 0;
bool mdns_on = false;
wifi_mode_t kmila_mode = WIFI_OFF;  // the radio as Kmila wants it (its network, its own network, a scan, off)
bool blocks_radio = false;          // a design's ESP-NOW block runs: it needs the station interface (D-HW34)

// The radio is Kmila's mode plus the station while a block uses it (an unjoined station when Kmila wants the radio
// off), so the design's ESP-NOW outlives Kmila's network changes, and the radio goes back to Kmila's mode when it stops.
void apply_radio() {
  if (blocks_radio && !(kmila_mode & WIFI_MODE_STA) && WiFi.isConnected()) WiFi.disconnect(false, false);
  WiFi.mode(blocks_radio ? wifi_mode_t(kmila_mode | WIFI_MODE_STA) : kmila_mode);
}

// Every radio mode change of Kmila's goes here.
void set_mode(wifi_mode_t mode) {
  kmila_mode = mode;
  apply_radio();
}
bool busy_announced = false;

// Set by the Wi-Fi task (events), read by loop().
volatile bool ev_got_ip = false;
volatile bool ev_joined = false;
volatile bool ev_left = false;
volatile uint8_t ev_reason = 0;

// A scan answered from loop() when it finishes (WiFi.scanNetworks is asynchronous here: the loop keeps serving).
bool scan_pending = false;
uint8_t scan_seq = 0;
bool scan_turned_radio_on = false;

void on_event(arduino_event_id_t event, arduino_event_info_t info) {
  switch (event) {
    case ARDUINO_EVENT_WIFI_STA_CONNECTED:
      ev_joined = true;
      break;
    case ARDUINO_EVENT_WIFI_STA_GOT_IP:
      ev_got_ip = true;
      break;
    case ARDUINO_EVENT_WIFI_STA_DISCONNECTED:
      // 8 = ASSOC_LEAVE: the board left on purpose (a new mode, WIFI_DROP); nothing to retry for.
      if (info.wifi_sta_disconnected.reason == 8) break;
      ev_reason = uint8_t(info.wifi_sta_disconnected.reason);
      ev_left = true;
      break;
    default:
      break;
  }
}

void load() {
  settings = WifiSettings{};
  settings.mode = nvs.getUChar("mode", kWifiOff);
  nvs.getString("ssid", settings.ssid, sizeof settings.ssid);
  nvs.getString("pass", settings.password, sizeof settings.password);
  nvs.getString("appass", settings.ap_password, sizeof settings.ap_password);
  nvs.getString("name", settings.name, sizeof settings.name);
  uint8_t blob[PairingTable::kBlobBytes];
  const size_t n = nvs.getBytes("pairs", blob, sizeof blob);
  if (n > 0 && !pcs.deserialize(blob, n)) {
    pcs.clear();
    DEBUG_LOG(2, "the paired PCs in the NVS are damaged (%u bytes): none is paired now; pair again over USB", unsigned(n));
  }
}

void save_settings() {
  nvs.putUChar("mode", settings.mode);
  nvs.putString("ssid", settings.ssid);
  nvs.putString("pass", settings.password);
  nvs.putString("appass", settings.ap_password);
  nvs.putString("name", settings.name);
}

void save_pairs() {
  uint8_t blob[PairingTable::kBlobBytes];
  nvs.putBytes("pairs", blob, pcs.serialize(blob));
}

void services(bool up) {
  if (up && !mdns_on) {
    tcp_server(true);
    if (MDNS.begin(host)) {
      MDNS.addService("kmila", "tcp", kTcpPort);
      MDNS.addServiceTxt("kmila", "tcp", "id", KMILA_BOARD_ID);
      char fw[16];
      snprintf(fw, sizeof fw, "%d.%d.%d", KMILA_FW_MAJOR, KMILA_FW_MINOR, KMILA_FW_PATCH);
      MDNS.addServiceTxt("kmila", "tcp", "fw", (const char*)fw);
      MDNS.addServiceTxt("kmila", "tcp", "var", KMILA_VARIANT_DEBUG ? "debug" : "raw");
      MDNS.addServiceTxt("kmila", "tcp", "busy", gate.open() ? "1" : "0");
      busy_announced = gate.open();
      mdns_on = true;
    } else {
      DEBUG_LOG(2, "mDNS did not start: the board answers at its IP address only");
    }
  } else if (!up) {
    if (mdns_on) MDNS.end();
    mdns_on = false;
    tcp_server(false);
  }
}

void start_station() {
  // A retry: end the failed attempt first, or ESP-IDF refuses the new settings while it is still connecting. The
  // ASSOC_LEAVE this may raise is ignored in on_event.
  if (WiFi.getMode() & WIFI_MODE_STA) WiFi.disconnect(false, false);
  WiFi.setHostname(host);  // before the interface starts, or DHCP announces the default name
  set_mode(WIFI_STA);
  WiFi.setAutoReconnect(false);  // the board retries itself, with its own waits and reasons
  WiFi.begin(settings.ssid, settings.password[0] ? settings.password : nullptr);
  state = kStateConnecting;
  join_started_ms = millis();
  ev_joined = false;
  ev_got_ip = false;
  ev_left = false;
}

void start_own_network() {
  set_mode(WIFI_AP);
  if (!WiFi.softAP(own_ssid, settings.ap_password)) {
    state = kStateOff;
    reason = kReasonOther;
    DEBUG_LOG(2, "the own network %s did not start", own_ssid);
    return;
  }
  state = kStateAccessPoint;
  reason = kReasonNone;
  services(true);
}

// Applies the saved mode from scratch: off, station, own network or auto.
void apply_mode() {
  services(false);
  set_mode(WIFI_OFF);  // stops the station and the own network, whichever was on
  uint8_t mac[6];
  esp_read_mac(mac, ESP_MAC_WIFI_STA);
  host_name(settings, mac, host);
  snprintf(own_ssid, sizeof own_ssid, "Kmila-%s", host + 6);  // after "kmila-"
  state = kStateOff;
  reason = kReasonNone;
  idf_reason = 0;
  attempt = 0;
  was_connected = false;
  fell_back = false;
  dropped = false;
  mode_started_ms = millis();
  switch (settings.mode) {
    case kWifiStation:
    case kWifiAuto:
      start_station();
      break;
    case kWifiAccessPoint:
      start_own_network();
      break;
    default:
      break;
  }
}

void follow_station() {
  const uint32_t now = millis();
  if (ev_got_ip) {
    ev_got_ip = false;
    if (state != kStateConnected) {
      if (was_connected) counters.reconnects++;
      state = kStateConnected;
      reason = kReasonNone;
      attempt = 0;
      was_connected = true;
      services(true);
      DEBUG_LOG(1, "Wi-Fi: on %s as %s (%s.local)", settings.ssid, WiFi.localIP().toString().c_str(), host);
    }
  }
  if (ev_left) {
    ev_left = false;
    const bool lost = state == kStateConnected;
    services(false);
    idf_reason = ev_reason;
    reason = reason_from_idf(ev_reason, lost);
    state = kStateRetrying;
    next_try_ms = now + retry_delay_ms(attempt);
    if (attempt < 255) attempt++;
    DEBUG_LOG(2, "Wi-Fi: %s %s (reason %u); trying again in %lu s", lost ? "lost" : "could not join", settings.ssid,
              ev_reason, (unsigned long)(retry_delay_ms(attempt - 1) / 1000));
  }
  if (state == kStateConnecting && ev_joined && now - join_started_ms > kDhcpTimeoutMs) {
    ev_joined = false;
    reason = kReasonNoAddress;
    idf_reason = 0;
    WiFi.disconnect();
    state = kStateRetrying;
    next_try_ms = now + retry_delay_ms(attempt);
    if (attempt < 255) attempt++;
  }
  if (state == kStateRetrying && int32_t(now - next_try_ms) >= 0) start_station();
  // Only when the network never gave an address since the mode started: a network that was there and drops for a
  // moment is retried, not abandoned until the next start.
  if (settings.mode == kWifiAuto && !fell_back && !was_connected && now - mode_started_ms > kAutoFallbackMs) {
    fell_back = true;
    services(false);
    WiFi.disconnect(true);
    DEBUG_LOG(2, "Wi-Fi: %s gave no address in %lu s: creating the own network %s", settings.ssid,
              (unsigned long)(kAutoFallbackMs / 1000), own_ssid);
    start_own_network();
  }
}

void finish_scan() {
  const int16_t found = WiFi.scanComplete();
  if (found == WIFI_SCAN_RUNNING) return;
  scan_pending = false;
  uint8_t body[kMaxBody];
  const int total = found < 0 ? 0 : found;
  body[0] = uint8_t(total > 255 ? 255 : total);
  size_t n = 2;
  uint8_t carried = 0;
  bool taken[64] = {};
  // Strongest first, while they fit in one frame.
  for (int round = 0; round < total && round < 64; round++) {
    int best = -1;
    for (int i = 0; i < total && i < 64; i++)
      if (!taken[i] && (best < 0 || WiFi.RSSI(i) > WiFi.RSSI(best))) best = i;
    if (best < 0) break;
    taken[best] = true;
    const String ssid = WiFi.SSID(best);
    const size_t len = ssid.length() > kMaxSsid ? kMaxSsid : ssid.length();
    if (n + 4 + len > kMaxBody) break;
    body[n++] = uint8_t(int8_t(WiFi.RSSI(best)));
    body[n++] = uint8_t(WiFi.channel(best));
    switch (WiFi.encryptionType(best)) {
      case WIFI_AUTH_OPEN: body[n++] = 0; break;
      case WIFI_AUTH_WEP: body[n++] = 1; break;
      case WIFI_AUTH_WPA_PSK: body[n++] = 2; break;
      case WIFI_AUTH_WPA2_PSK: body[n++] = 3; break;
      case WIFI_AUTH_WPA_WPA2_PSK: body[n++] = 4; break;
      case WIFI_AUTH_WPA2_ENTERPRISE: body[n++] = 5; break;
      case WIFI_AUTH_WPA3_PSK: body[n++] = 6; break;
      case WIFI_AUTH_WPA2_WPA3_PSK: body[n++] = 7; break;
      default: body[n++] = 255; break;
    }
    body[n++] = uint8_t(len);
    memcpy(body + n, ssid.c_str(), len);
    n += len;
    carried++;
  }
  body[1] = carried;
  WiFi.scanDelete();
  if (scan_turned_radio_on) set_mode(WIFI_OFF);
  send_to(kUsb, kWifiScanReply, scan_seq, body, uint8_t(n));
}

}  // namespace

void wifi_begin() {
  // ESP-IDF writes its own messages ("E (7577) wifi: …") to UART0, the protocol's cable: they would cut into frames.
  // The board reports through LOG frames and WIFI_STATUS instead.
  esp_log_level_set("*", ESP_LOG_NONE);
  WiFi.persistent(false);  // the board keeps its own settings; the core must not store the password a second time
  // The IDF's receive buffers (8 static), not the core's default of 4: with 4 and an A-MPDU reorder window of 6, one
  // frame lost on the air held the following ones until the session timed out (bench, 2026-12-18: a TCP segment
  // retransmitted three times and never delivered, the data after it queued for 3 s). Costs ≈ 6 KiB of RAM.
  WiFi.useStaticBuffers(true);
  WiFi.onEvent(on_event);
  if (!nvs.begin("kmila", false)) DEBUG_LOG(2, "the NVS did not open: Wi-Fi settings and paired PCs are not kept");
  load();
  apply_mode();
}

void wifi_loop() {
  if (scan_pending) finish_scan();
  if (dropped) {
    if (int32_t(millis() - drop_until_ms) >= 0) {
      DEBUG_LOG(1, "Wi-Fi: WIFI_DROP over, joining again");
      apply_mode();
    }
    return;
  }
  if (state == kStateConnecting || state == kStateConnected || state == kStateRetrying) follow_station();
  if (mdns_on && busy_announced != gate.open()) {
    busy_announced = gate.open();
    MDNS.addServiceTxt("kmila", "tcp", "busy", busy_announced ? "1" : "0");
  }
}

const PairingTable& paired_pcs() { return pcs; }

bool wifi_has_network() { return state == kStateConnected || state == kStateAccessPoint; }

void wifi_blocks_radio(bool on) {
  blocks_radio = on;
  apply_radio();  // on with the radio off: a station joined to nothing, on ESP-NOW's channel 1
}

void wifi_scan(const Frame& f) {
  if (scan_pending) return ack(f.seq, kBusy);
  scan_turned_radio_on = WiFi.getMode() == WIFI_OFF;
  if (scan_turned_radio_on) set_mode(WIFI_STA);
  if (WiFi.scanNetworks(true) == WIFI_SCAN_FAILED) {
    if (scan_turned_radio_on) set_mode(WIFI_OFF);
    // ESP-IDF refuses a scan while the station is joining a network: it is a matter of seconds.
    DEBUG_LOG(2, "Wi-Fi scan did not start (the board may be joining %s): try again in a few seconds", settings.ssid);
    return ack(f.seq, kBusy);
  }
  scan_pending = true;
  scan_seq = f.seq;
}

void wifi_config(const Frame& f) {
  WifiSettings next = settings;
  const AckStatus status = apply_wifi_config(f.body, f.body_len, next);
  if (status != kOk) {
    DEBUG_LOG(2, "WIFI_CONFIG refused (status %u): see the rules in docs/PROTOCOLO.md", status);
    return ack(f.seq, status);
  }
  settings = next;
  save_settings();
  ack(f.seq, kOk);
  apply_mode();
}

void wifi_status(const Frame& f) {
  uint8_t body[kMaxBody];
  size_t n = 0;
  body[n++] = settings.mode;
  body[n++] = dropped ? uint8_t(kStateRetrying) : state;
  body[n++] = reason;
  body[n++] = idf_reason;
  const bool on_network = state == kStateConnected;
  body[n++] = uint8_t(int8_t(on_network ? WiFi.RSSI() : 0));
  body[n++] = uint8_t(state == kStateAccessPoint ? WiFi.channel() : on_network ? WiFi.channel() : 0);
  const IPAddress ip = state == kStateAccessPoint ? WiFi.softAPIP() : on_network ? WiFi.localIP() : IPAddress(0, 0, 0, 0);
  for (int i = 0; i < 4; i++) body[n++] = ip[i];
  body[n++] = uint8_t(kTcpPort & 0xFF);
  body[n++] = uint8_t(kTcpPort >> 8);
  body[n++] = uint8_t(state == kStateAccessPoint ? WiFi.softAPgetStationNum() : 0);
  const char* net = state == kStateAccessPoint ? own_ssid : settings.ssid;
  for (const char* text : {net, (const char*)host}) {
    const size_t len = strlen(text);
    body[n++] = uint8_t(len);
    memcpy(body + n, text, len);
    n += len;
  }
  body[n++] = uint8_t(pcs.count());
  for (size_t i = 0; i < pcs.count(); i++) {
    const size_t len = strlen(pcs.at(i).name);
    body[n++] = uint8_t(len);
    memcpy(body + n, pcs.at(i).name, len);
    n += len;
  }
  send(kWifiStatusReply, f.seq, body, uint8_t(n));
}

void wifi_forget(const Frame& f) {
  settings = WifiSettings{};
  save_settings();
  ack(f.seq, kOk);
  apply_mode();
}

void pair(const Frame& f) {
  if (f.body_len < 1 || f.body_len != 1 + f.body[0] + kPairingKeyBytes) return ack(f.seq, kBadLength);
  const AckStatus status = pcs.add(f.body + 1, f.body[0], f.body + 1 + f.body[0]);
  if (status == kOk) save_pairs();
  ack(f.seq, status);
}

void unpair(const Frame& f) {
  if (f.body_len < 1 || f.body_len != 1 + f.body[0]) return ack(f.seq, kBadLength);
  if (pcs.remove(f.body + 1, f.body[0])) save_pairs();
  ack(f.seq, kOk);
}

void wifi_drop(const Frame& f) {
#if KMILA_VARIANT_DEBUG
  if (f.body_len != 4) return ack(f.seq, kBadLength);
  const uint32_t ms = get_u32(f.body);
  ack(f.seq, kOk);
  DEBUG_LOG(1, "Wi-Fi: WIFI_DROP for %lu ms", (unsigned long)ms);
  services(false);
  set_mode(WIFI_OFF);
  dropped = true;
  drop_until_ms = millis() + ms;
  reason = kReasonLost;
  idf_reason = 0;
#else
  ack(f.seq, kNotSupported);  // a test hook: only the debug variant has it
#endif
}

void wifi_session(bool tcp_session_open) {
  // Power saving adds 50–100 ms to each round trip: off while a session runs over Wi-Fi.
  WiFi.setSleep(!tcp_session_open);
}

}  // namespace bridge
