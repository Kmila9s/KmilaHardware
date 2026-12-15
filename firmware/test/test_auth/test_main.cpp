// The firmware's HMAC (lib/kmila_auth over mbedTLS) and signed codec (lib/kmila_link) against the signed session of
// conformance/auth.txt (as auth_vectors.h, written by gen_frames.py with Python's hmac). It runs on the PC with the
// system's libmbedcrypto (pio test -e native_crypto) and on the board, with ESP-IDF's mbedTLS and its SHA hardware:
//   pio test -e esp32dev_debug -f test_auth --upload-port /dev/ttyUSB0   (then flash the bridge firmware again)
#include <stdio.h>
#include <string.h>
#include <unity.h>

#include <initializer_list>

#include "../../../conformance/auth_vectors.h"
#include "kmila_auth.h"
#include "kmila_link.h"

#ifdef ARDUINO
#include <Arduino.h>
#endif

using namespace kmila;
using namespace kmila_vectors;

namespace {

char message[200];

void same(const uint8_t* expected, const uint8_t* got, size_t n, const char* what) {
  char e[80] = {}, g[80] = {};
  for (size_t i = 0; i < n && i < 32; i++) {
    snprintf(e + 2 * i, 3, "%02x", expected[i]);
    snprintf(g + 2 * i, 3, "%02x", got[i]);
  }
  snprintf(message, sizeof message, "%s: expected %s, got %s", what, e, g);
  TEST_ASSERT_TRUE_MESSAGE(memcmp(expected, got, n) == 0, message);
}

void test_handshake_matches_python() {
  Authenticator auth(hmac_sha256);
  uint8_t out[32];
  TEST_ASSERT_TRUE_MESSAGE(auth.host_tag(kKey, kNonceB, kNonceH, out), "mbedTLS computes the host tag");
  same(kTagH, out, 32, "host tag");
  TEST_ASSERT_TRUE_MESSAGE(auth.board_tag(kKey, kNonceB, kNonceH, out), "mbedTLS computes the board tag");
  same(kTagB, out, 32, "board tag");
  TEST_ASSERT_TRUE_MESSAGE(auth.session_key(kKey, kNonceB, kNonceH, out), "mbedTLS computes the session key");
  same(kSessionKey, out, 32, "session key");
  PairingTable pcs;
  pcs.add((const uint8_t*)"mac", 3, kKey);
  TEST_ASSERT_EQUAL_INT_MESSAGE(0, auth.find(pcs, kNonceB, kNonceH, kTagH), "the reference AUTH finds the paired PC");
}

void test_frame_tags_match_python() {
  Authenticator auth(hmac_sha256);
  for (const TaggedVector& v : kTagged) {
    uint8_t tag[8];
    TEST_ASSERT_TRUE_MESSAGE(auth.frame_tag(kSessionKey, v.dir, v.n, v.raw, v.raw_len, tag), v.name);
    same(v.tag, tag, 8, v.name);
  }
}

void test_board_reads_the_host_frames_and_signs_its_own() {
  Authenticator auth(hmac_sha256);
  SignedCodec board;
  board.start(&auth, kSessionKey, kDirBoard);
  for (int i : {0, 1}) {  // host_ping_n0, host_write_n1: the host's first two frames, in order
    Frame f{};
    const DecodeResult r = board.decode(kTagged[i].wire, kTagged[i].wire_len - 1, f);
    snprintf(message, sizeof message, "%s must read on the board (result %d)", kTagged[i].name, r);
    TEST_ASSERT_EQUAL_INT_MESSAGE(kDecoded, r, message);
  }
  Frame pong{};
  pong.type = 0x86;
  pong.seq = 0x01;
  uint8_t wire[kMaxSignedWire];
  const size_t n = board.encode(pong, wire);
  snprintf(message, sizeof message, "the board's first frame (PONG #1) is board_pong_n0: %zu bytes, reference %zu", n, kTagged[2].wire_len);
  TEST_ASSERT_TRUE_MESSAGE(n == kTagged[2].wire_len, message);
  same(kTagged[2].wire, wire, n, "board_pong_n0 on the wire");
}

#ifdef ARDUINO
// What one frame's tag costs on the board: it bounds the frames per second of a
// Wi-Fi session. 500 µs would still leave 2 000 signed frames per second; the measured value goes to the output.
void test_frame_tag_cost_on_the_board() {
  Authenticator auth(hmac_sha256);
  uint8_t tag[8];
  const uint32_t start = micros();
  for (int i = 0; i < 200; i++) auth.frame_tag(kSessionKey, kDirBoard, uint32_t(i), kTagged[1].raw, kTagged[1].raw_len, tag);
  const uint32_t each = (micros() - start) / 200;
  snprintf(message, sizeof message, "one frame tag costs %lu us on the board (200 tags of a %u-byte WRITE)", (unsigned long)each,
           unsigned(kTagged[1].raw_len));
  TEST_MESSAGE(message);
  TEST_ASSERT_TRUE_MESSAGE(each < 500, message);
}
#endif

void run_all() {
  UNITY_BEGIN();
  RUN_TEST(test_handshake_matches_python);
  RUN_TEST(test_frame_tags_match_python);
  RUN_TEST(test_board_reads_the_host_frames_and_signs_its_own);
#ifdef ARDUINO
  RUN_TEST(test_frame_tag_cost_on_the_board);
#endif
  UNITY_END();
}

}  // namespace

#ifdef ARDUINO
void setup() {
  delay(2000);  // the test runner opens the port and resets the board: let it listen first
  run_all();
}
void loop() {}
#else
int main(int, char**) {
  run_all();
  return 0;
}
#endif
