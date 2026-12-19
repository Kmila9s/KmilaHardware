// Links and sessions (lib/kmila_link): frames split per link, one session for one link at a time, what each order
// may do on each link, the paired PCs, the AUTH throttle and the signed codec's counters (with a stand-in HMAC; the
// real one is checked against conformance/auth.txt in test_auth).
// Run: pio test -e native -f test_link
#include <stdio.h>
#include <string.h>
#include <unity.h>

#include <initializer_list>

#include "kmila_link.h"

using namespace kmila;

namespace {

char message[200];

// Not an HMAC: a keyed checksum good enough to tell keys, data and counters apart in these logic tests.
bool fake_hmac(const uint8_t* key, size_t key_len, const uint8_t* data, size_t len, uint8_t* out) {
  for (int i = 0; i < 32; i++) out[i] = uint8_t(i * 31 + 7);
  for (size_t i = 0; i < key_len; i++) out[i % 32] ^= uint8_t(key[i] + i);
  for (size_t i = 0; i < len; i++) out[(i * 7) % 32] = uint8_t(out[(i * 7) % 32] * 33 + data[i] + 1);
  return true;
}

bool broken_hmac(const uint8_t*, size_t, const uint8_t*, size_t, uint8_t* out) {
  memset(out, 0, 32);
  return false;
}

void test_assembler_splits_at_zero_and_drops_long_blocks() {
  FrameAssembler a;
  const uint8_t bytes[] = {0x00, 0x11, 0x22, 0x00, 0x33, 0x00};
  int blocks = 0;
  size_t sizes[2] = {};
  for (uint8_t b : bytes)
    if (a.push(b, 260)) sizes[blocks++] = a.size();
  snprintf(message, sizeof message, "expected 2 blocks of 2 and 1 bytes; got %d (%zu, %zu)", blocks, sizes[0], sizes[1]);
  TEST_ASSERT_TRUE_MESSAGE(blocks == 2 && sizes[0] == 2 && sizes[1] == 1, message);

  FrameAssembler b;
  bool done = false;
  for (int i = 0; i < 300; i++) done |= b.push(0x55, 260);
  done |= b.push(0x00, 260);
  TEST_ASSERT_FALSE_MESSAGE(done, "a block of 300 bytes over a limit of 260 is noise: dropped at its 0x00");
  TEST_ASSERT_TRUE_MESSAGE(b.push(0x42, 260) == false && b.push(0x00, 260) && b.size() == 1,
                           "after a dropped block the next one reads normally");
}

void test_one_session_for_one_link() {
  SessionGate gate;
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kNoSession, gate.admit(kUsb, false, kPing), "no session yet: PING gets NO_SESSION");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, gate.admit(kUsb, false, kHello), "HELLO is always handled");
  gate.take(kUsb, 100);
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, gate.admit(kUsb, false, kWrite), "the owner's orders are handled");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, gate.admit(kUsb, false, kWifiConfig), "Wi-Fi settings over the owning USB link");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kBusy, gate.admit(kTcpA, false, kAuth), "AUTH while USB has the board: BUSY");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kLinkBusy, gate.hello_state(kTcpA, false),
                                  "a hello over TCP while USB has the board: busy, not over Wi-Fi, no challenge");
  gate.end();
  gate.take(kTcpA, 200);
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kBusy, gate.admit(kUsb, false, kWrite), "USB while Wi-Fi has the board: BUSY");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, gate.admit(kUsb, false, kWifiStatus), "WIFI_STATUS over USB is read-only: allowed");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, gate.admit(kUsb, false, kWifiDrop), "WIFI_DROP (tests) over USB: allowed");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kLinkBusy | kLinkOwnerWifi, gate.hello_state(kUsb, false), "USB hello: busy over Wi-Fi");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kBusy, gate.admit(kTcpB, false, kAuth), "a second TCP connection: BUSY");
  TEST_ASSERT_TRUE_MESSAGE(gate.expired(3201, 3000) && !gate.expired(3200, 3000), "3 s without frames ends the session");
}

void test_tcp_orders_need_auth_and_usb_only_orders_stay_on_usb() {
  SessionGate gate;
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kLinkNeedsAuth, gate.hello_state(kTcpA, false), "a free board asks TCP for AUTH");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kAuthRequired, gate.admit(kTcpA, false, kPing), "PING before AUTH: AUTH_REQUIRED");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, gate.admit(kTcpA, false, kAuth), "AUTH on a free board is handled");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kUsbOnly, gate.admit(kTcpA, true, kPair), "PAIR over TCP: USB_ONLY");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kUsbOnly, gate.admit(kTcpA, false, kWifiConfig), "WIFI_CONFIG over TCP: USB_ONLY");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kUsbOnly, gate.admit(kTcpA, true, kSetBaud), "SET_BAUD over TCP: USB_ONLY");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kNotSupported, gate.admit(kUsb, false, kAuth), "AUTH over USB: NOT_SUPPORTED");
  gate.take(kTcpA, 0);
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(0, gate.hello_state(kTcpA, true), "the owner's hello again: nothing to ask");
}

void test_pairing_table_replaces_fills_and_round_trips() {
  PairingTable t;
  uint8_t key[32];
  memset(key, 0x11, sizeof key);
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, t.add((const uint8_t*)"mac", 3, key), "pair mac");
  key[0] = 0x22;
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kOk, t.add((const uint8_t*)"mac", 3, key), "the same name replaces its key");
  TEST_ASSERT_TRUE_MESSAGE(t.count() == 1 && t.at(0).key[0] == 0x22, "one PC, with the new key");
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kBadArgument, t.add((const uint8_t*)"con espacio", 11, key), "a name with a space");
  for (const char* n : {"a", "b", "c"}) t.add((const uint8_t*)n, 1, key);
  TEST_ASSERT_EQUAL_UINT8_MESSAGE(kPairingFull, t.add((const uint8_t*)"e", 1, key), "a fifth PC: PAIRING_FULL");
  uint8_t blob[PairingTable::kBlobBytes];
  const size_t n = t.serialize(blob);
  PairingTable back;
  snprintf(message, sizeof message, "4 PCs serialize in %zu bytes and must read back as 4", n);
  TEST_ASSERT_TRUE_MESSAGE(back.deserialize(blob, n) && back.count() == 4 && strcmp(back.at(0).name, "mac") == 0, message);
  TEST_ASSERT_FALSE_MESSAGE(back.deserialize(blob, n - 1), "a cut blob is refused (the NVS was damaged)");
  TEST_ASSERT_TRUE_MESSAGE(t.remove((const uint8_t*)"b", 1) && t.count() == 3 && !t.remove((const uint8_t*)"b", 1),
                           "remove b once; a second time finds nothing");
  TEST_ASSERT_TRUE_MESSAGE(t.remove(nullptr, 0) && t.count() == 0, "an empty name forgets every PC");
}

void test_throttle_waits_after_three_failures() {
  AuthThrottle th;
  th.failed(1000);
  th.failed(1100);
  TEST_ASSERT_TRUE_MESSAGE(th.allowed(1200), "after 2 failures AUTH is still tried");
  th.failed(1200);
  TEST_ASSERT_FALSE_MESSAGE(th.allowed(1500), "after 3 failures, not within 1 s");
  TEST_ASSERT_TRUE_MESSAGE(th.allowed(2200), "after 3 failures, again after 1 s");
  th.succeeded();
  TEST_ASSERT_TRUE_MESSAGE(th.allowed(2201), "a success clears the count");
}

void test_auth_finds_the_paired_pc_and_nothing_else() {
  Authenticator auth(fake_hmac);
  PairingTable t;
  uint8_t k1[32], k2[32], nb[16], nh[16], tag[32];
  memset(k1, 1, 32);
  memset(k2, 2, 32);
  memset(nb, 0xA0, 16);
  memset(nh, 0xC0, 16);
  t.add((const uint8_t*)"uno", 3, k1);
  t.add((const uint8_t*)"dos", 3, k2);
  auth.host_tag(k2, nb, nh, tag);
  TEST_ASSERT_EQUAL_INT_MESSAGE(1, auth.find(t, nb, nh, tag), "the tag of key 2 finds PC «dos»");
  tag[5] ^= 1;
  TEST_ASSERT_EQUAL_INT_MESSAGE(-1, auth.find(t, nb, nh, tag), "an altered tag finds nobody");
  uint8_t zero[32] = {};
  Authenticator broken(broken_hmac);
  TEST_ASSERT_EQUAL_INT_MESSAGE(-1, broken.find(t, nb, nh, zero), "an HMAC that fails never matches, not even a zero tag");
}

void test_signed_codec_counts_and_refuses_replays() {
  Authenticator auth(fake_hmac);
  uint8_t ks[32];
  memset(ks, 7, 32);
  SignedCodec board, host;
  board.start(&auth, ks, kDirBoard);
  host.start(&auth, ks, kDirHost);
  Frame f{};
  f.type = kPong;
  f.seq = 3;
  uint8_t wire[kMaxSignedWire];
  const size_t n = host.encode(f, wire);
  Frame got{};
  TEST_ASSERT_EQUAL_INT_MESSAGE(kDecoded, board.decode(wire, n - 1, got), "the host's first frame reads on the board");
  TEST_ASSERT_TRUE_MESSAGE(got.type == kPong && got.seq == 3 && board.received() == 1, "same frame, counter at 1");
  TEST_ASSERT_EQUAL_INT_MESSAGE(kBadTag, board.decode(wire, n - 1, got), "the same frame again is a replay: BAD_TAG");
  TEST_ASSERT_EQUAL_UINT32_MESSAGE(1, board.received(), "a bad tag does not move the counter");
  const size_t m = board.encode(f, wire);
  TEST_ASSERT_EQUAL_INT_MESSAGE(kBadTag, board.decode(wire, m - 1, got), "the board does not accept its own direction");
}

}  // namespace

int main(int, char**) {
  UNITY_BEGIN();
  RUN_TEST(test_assembler_splits_at_zero_and_drops_long_blocks);
  RUN_TEST(test_one_session_for_one_link);
  RUN_TEST(test_tcp_orders_need_auth_and_usb_only_orders_stay_on_usb);
  RUN_TEST(test_pairing_table_replaces_fills_and_round_trips);
  RUN_TEST(test_throttle_waits_after_three_failures);
  RUN_TEST(test_auth_finds_the_paired_pc_and_nothing_else);
  RUN_TEST(test_signed_codec_counts_and_refuses_replays);
  return UNITY_END();
}
