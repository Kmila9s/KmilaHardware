// The board's Wi-Fi settings (revision 2; docs/PROTOCOLO.md, «Wi-Fi»): the rules WIFI_CONFIG must meet (the same the
// host checks in WifiSettings.Problems), the board's mDNS name, the meaning of ESP-IDF's disconnect reasons and the
// waits between reconnections. Plain C++, tested natively.
#pragma once
#include <stddef.h>
#include <stdint.h>

#include "kmila_proto.h"

namespace kmila {

enum WifiModeId : uint8_t { kWifiOff = 0, kWifiStation = 1, kWifiAccessPoint = 2, kWifiAuto = 3 };
enum WifiChange : uint8_t { kChangeNetwork = 1 << 0, kChangeApPassword = 1 << 1, kChangeName = 1 << 2 };
enum WifiStateId : uint8_t { kStateOff = 0, kStateConnecting = 1, kStateConnected = 2, kStateRetrying = 3, kStateAccessPoint = 4 };
enum WifiReasonId : uint8_t {
  kReasonNone = 0, kReasonNotFound = 1, kReasonPassword = 2, kReasonAssociation = 3, kReasonNoAddress = 4,
  kReasonLost = 5, kReasonOther = 6,
};

constexpr size_t kMaxSsid = 32;
constexpr size_t kMaxWifiPassword = 64;  // 63 characters, or 64 hexadecimal digits
constexpr size_t kMaxApPassword = 63;
constexpr size_t kMaxBoardName = 20;
constexpr uint16_t kTcpPort = 7269;

struct WifiSettings {
  uint8_t mode = kWifiOff;
  char ssid[kMaxSsid + 1] = {};
  char password[kMaxWifiPassword + 1] = {};
  char ap_password[kMaxApPassword + 1] = {};
  char name[kMaxBoardName + 1] = {};
};

// Applies a WIFI_CONFIG body to `s` only if all of it is valid: kOk, kBadLength (the body's shape) or kWifiBadConfig.
AckStatus apply_wifi_config(const uint8_t* body, size_t len, WifiSettings& s);

bool ssid_valid(const uint8_t* ssid, size_t len);
bool password_valid(const uint8_t* password, size_t len, bool allow_open);
bool board_name_valid(const uint8_t* name, size_t len);

// "kmila-<name>", or "kmila-<last 3 bytes of the MAC in hex>" without a name (out: 32 bytes).
void host_name(const WifiSettings& s, const uint8_t* mac, char* out);

// The meaning of an ESP-IDF disconnect reason (wifi_err_reason_t); was_connected tells a lost link from a failed join.
uint8_t reason_from_idf(uint8_t idf, bool was_connected);

// Wait before reconnection number `attempt` (0, 1, …): 1 s, 2 s, 4 s … at most 30 s.
uint32_t retry_delay_ms(uint8_t attempt);

}  // namespace kmila
