#include "kmila_wifi_cfg.h"

#include <stdio.h>
#include <string.h>

namespace kmila {

bool ssid_valid(const uint8_t* ssid, size_t len) {
  if (len == 0 || len > kMaxSsid) return false;
  for (size_t i = 0; i < len; i++)
    if (ssid[i] == 0) return false;  // kept as a C string
  return true;
}

static bool printable(uint8_t c) { return c >= 0x20 && c <= 0x7E; }
static bool hex(uint8_t c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'); }

bool password_valid(const uint8_t* password, size_t len, bool allow_open) {
  if (len == 0) return allow_open;
  if (len == 64) {
    if (!allow_open) return false;  // the own network takes a passphrase only
    for (size_t i = 0; i < len; i++)
      if (!hex(password[i])) return false;
    return true;
  }
  if (len < 8 || len > 63) return false;
  for (size_t i = 0; i < len; i++)
    if (!printable(password[i])) return false;
  return true;
}

bool board_name_valid(const uint8_t* name, size_t len) {
  if (len == 0 || len > kMaxBoardName || name[0] == '-' || name[len - 1] == '-') return false;
  for (size_t i = 0; i < len; i++) {
    const uint8_t c = name[i];
    if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) return false;
  }
  return true;
}

AckStatus apply_wifi_config(const uint8_t* body, size_t len, WifiSettings& s) {
  if (len < 6) return kBadLength;
  const uint8_t mode = body[0], changes = body[1];
  const uint8_t* text[4];
  size_t text_len[4];
  size_t at = 2;
  for (int i = 0; i < 4; i++) {
    if (at >= len) return kBadLength;
    text_len[i] = body[at++];
    if (at + text_len[i] > len) return kBadLength;
    text[i] = body + at;
    at += text_len[i];
  }
  if (at != len) return kBadLength;
  if (mode > kWifiAuto || (changes & ~(kChangeNetwork | kChangeApPassword | kChangeName)) != 0) return kWifiBadConfig;
  // Every text must agree with its bit: set and valid when its bit is on, empty when it is off.
  if (changes & kChangeNetwork) {
    if (!ssid_valid(text[0], text_len[0]) || !password_valid(text[1], text_len[1], true)) return kWifiBadConfig;
  } else if (text_len[0] != 0 || text_len[1] != 0) {
    return kWifiBadConfig;
  }
  if (changes & kChangeApPassword) {
    if (!password_valid(text[2], text_len[2], false)) return kWifiBadConfig;
  } else if (text_len[2] != 0) {
    return kWifiBadConfig;
  }
  if (changes & kChangeName) {
    if (!board_name_valid(text[3], text_len[3])) return kWifiBadConfig;
  } else if (text_len[3] != 0) {
    return kWifiBadConfig;
  }
  // The mode must have what it needs, counting what is already saved.
  const bool has_network = (changes & kChangeNetwork) || s.ssid[0] != 0;
  const bool has_ap = (changes & kChangeApPassword) || s.ap_password[0] != 0;
  if ((mode == kWifiStation || mode == kWifiAuto) && !has_network) return kWifiBadConfig;
  if ((mode == kWifiAccessPoint || mode == kWifiAuto) && !has_ap) return kWifiBadConfig;

  s.mode = mode;
  if (changes & kChangeNetwork) {
    memcpy(s.ssid, text[0], text_len[0]);
    s.ssid[text_len[0]] = 0;
    memcpy(s.password, text[1], text_len[1]);
    s.password[text_len[1]] = 0;
  }
  if (changes & kChangeApPassword) {
    memcpy(s.ap_password, text[2], text_len[2]);
    s.ap_password[text_len[2]] = 0;
  }
  if (changes & kChangeName) {
    memcpy(s.name, text[3], text_len[3]);
    s.name[text_len[3]] = 0;
  }
  return kOk;
}

void host_name(const WifiSettings& s, const uint8_t* mac, char* out) {
  if (s.name[0] != 0) snprintf(out, 32, "kmila-%s", s.name);
  else snprintf(out, 32, "kmila-%02x%02x%02x", mac[3], mac[4], mac[5]);
}

uint8_t reason_from_idf(uint8_t idf, bool was_connected) {
  switch (idf) {
    case 0: return kReasonNone;
    case 201:  // NO_AP_FOUND
    case 210:  // NO_AP_FOUND_W_COMPATIBLE_SECURITY
    case 211:  // NO_AP_FOUND_IN_AUTHMODE_THRESHOLD
    case 212:  // NO_AP_FOUND_IN_RSSI_THRESHOLD
      return kReasonNotFound;
    case 2:    // AUTH_EXPIRE
    case 15:   // 4WAY_HANDSHAKE_TIMEOUT: the usual sign of a wrong WPA2 password
    case 202:  // AUTH_FAIL
    case 204:  // HANDSHAKE_TIMEOUT
      return kReasonPassword;
    case 203:  // ASSOC_FAIL
    case 205:  // CONNECTION_FAIL
      return kReasonAssociation;
    case 200:  // BEACON_TIMEOUT
      return was_connected ? kReasonLost : kReasonNotFound;
    default:
      return was_connected ? kReasonLost : kReasonOther;
  }
}

uint32_t retry_delay_ms(uint8_t attempt) {
  if (attempt >= 5) return 30000;
  const uint32_t ms = 1000u << attempt;  // 1, 2, 4, 8, 16 s
  return ms > 30000 ? 30000 : ms;
}

}  // namespace kmila
