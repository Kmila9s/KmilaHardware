// Wi-Fi settings (lib/kmila_wifi_cfg): the rules of WIFI_CONFIG (the same the host checks), the mDNS name, the meaning
// of ESP-IDF's disconnect reasons and the waits between reconnections.
// Run: pio test -e native -f test_wifi_cfg
#include <stdio.h>
#include <string.h>
#include <unity.h>

#include <initializer_list>

#include "kmila_wifi_cfg.h"

using namespace kmila;

namespace {

char message[200];

size_t body(uint8_t* out, uint8_t mode, uint8_t changes, const char* ssid, const char* pass, const char* ap, const char* name) {
  size_t n = 0;
  out[n++] = mode;
  out[n++] = changes;
  for (const char* t : {ssid, pass, ap, name}) {
    const size_t l = strlen(t);
    out[n++] = uint8_t(l);
    memcpy(out + n, t, l);
    n += l;
  }
  return n;
}

void test_station_settings_are_saved() {
  WifiSettings s;
  uint8_t b[200];
  const size_t n = body(b, kWifiStation, kChangeNetwork, "aula-2.4", "contrasena-12", "", "");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, apply_wifi_config(b, n, s), "a station with a WPA2 password");
  TEST_ASSERT_TRUE_MESSAGE(s.mode == kWifiStation && strcmp(s.ssid, "aula-2.4") == 0 && strcmp(s.password, "contrasena-12") == 0,
                           "mode, network and password saved");
}

void test_bad_settings_change_nothing() {
  WifiSettings s;
  uint8_t b[200];
  struct Case {
    const char* what;
    uint8_t mode, changes;
    const char *ssid, *pass, *ap, *name;
  } cases[] = {
      {"a password of 5 characters", kWifiStation, kChangeNetwork, "aula", "corta", "", ""},
      {"an empty network name", kWifiStation, kChangeNetwork, "", "contrasena-12", "", ""},
      {"a network name of 33 bytes", kWifiStation, kChangeNetwork, "123456789012345678901234567890123", "", "", ""},
      {"an open own network", kWifiAccessPoint, kChangeApPassword, "", "", "", ""},
      {"a name with an uppercase letter", kWifiOff, kChangeName, "", "", "", "Lab1"},
      {"a name ending in '-'", kWifiOff, kChangeName, "", "", "", "lab-"},
      {"a password without its bit", kWifiOff, 0, "", "x", "", ""},
      {"station mode with no network saved", kWifiStation, 0, "", "", "", ""},
      {"auto mode without an own-network password", kWifiAuto, kChangeNetwork, "aula", "", "", ""},
      {"mode 4", 4, 0, "", "", "", ""},
  };
  for (const Case& c : cases) {
    const size_t n = body(b, c.mode, c.changes, c.ssid, c.pass, c.ap, c.name);
    const AckStatus got = apply_wifi_config(b, n, s);
    snprintf(message, sizeof message, "%s must be refused with WIFI_BAD_CONFIG (17); got %u", c.what, got);
    TEST_ASSERT_EQUAL_UINT8_MESSAGE(kWifiBadConfig, got, message);
    TEST_ASSERT_TRUE_MESSAGE(s.mode == kWifiOff && s.ssid[0] == 0, "a refused config changes nothing");
  }
  b[0] = kWifiOff;
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kBadLength, apply_wifi_config(b, 5, s), "a body cut before its texts: BAD_LENGTH");
}

void test_open_networks_hex_keys_and_auto_mode() {
  WifiSettings s;
  uint8_t b[200];
  size_t n = body(b, kWifiStation, kChangeNetwork, "abierta", "", "", "");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, apply_wifi_config(b, n, s), "an open network (empty password)");
  n = body(b, kWifiStation, kChangeNetwork, "wpa", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "", "");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, apply_wifi_config(b, n, s), "a 64-digit hexadecimal key");
  n = body(b, kWifiAuto, kChangeApPassword | kChangeName, "", "", "clave-de-la-placa", "lab1");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, apply_wifi_config(b, n, s), "auto with the saved network and a new own-network password");
  TEST_ASSERT_TRUE_MESSAGE(strcmp(s.ssid, "wpa") == 0 && strcmp(s.name, "lab1") == 0, "what was not changed is kept");
}

void test_host_names() {
  WifiSettings s;
  const uint8_t mac[6] = {0x24, 0x6f, 0x28, 0xa1, 0xb2, 0xc3};
  char out[32];
  host_name(s, mac, out);
  TEST_ASSERT_EQUAL_STRING_MESSAGE("kmila-a1b2c3", out, "without a name: kmila-<last 3 MAC bytes>");
  strcpy(s.name, "lab1");
  host_name(s, mac, out);
  TEST_ASSERT_EQUAL_STRING_MESSAGE("kmila-lab1", out, "with a name: kmila-<name>");
}

void test_reasons_and_waits() {
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kReasonNotFound, reason_from_idf(201, false), "201 NO_AP_FOUND: the network is not seen");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kReasonPassword, reason_from_idf(15, false), "15 4WAY_HANDSHAKE_TIMEOUT: the password");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kReasonPassword, reason_from_idf(202, false), "202 AUTH_FAIL: the password");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kReasonLost, reason_from_idf(200, true), "200 BEACON_TIMEOUT after joining: lost");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kReasonNotFound, reason_from_idf(200, false), "200 BEACON_TIMEOUT before joining: not seen");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kReasonOther, reason_from_idf(99, false), "an unknown code: other (the code goes along)");
  const uint32_t expected[] = {1000, 2000, 4000, 8000, 16000, 30000, 30000};
  for (uint8_t i = 0; i < 7; i++) {
    snprintf(message, sizeof message, "wait before reconnection %u", i);
    TEST_ASSERT_EQUAL_UINT32_MESSAGE(expected[i], retry_delay_ms(i), message);
  }
}

}  // namespace

int main(int, char**) {
  UNITY_BEGIN();
  RUN_TEST(test_station_settings_are_saved);
  RUN_TEST(test_bad_settings_change_nothing);
  RUN_TEST(test_open_networks_hex_keys_and_auto_mode);
  RUN_TEST(test_host_names);
  RUN_TEST(test_reasons_and_waits);
  return UNITY_END();
}
