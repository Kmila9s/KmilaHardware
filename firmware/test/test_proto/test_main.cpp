// The firmware's codec against conformance/frames.txt, the same vectors the host is tested with.
// Run: pio test -e native (from firmware/; the file is read relative to it, or from KMILA_CONFORMANCE).
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unity.h>

#include "kmila_proto.h"

using namespace kmila;

namespace {

struct Vector {
  char name[64];
  uint8_t payload[kMaxRaw];
  size_t payload_len;
  uint16_t crc;
  uint8_t wire[kMaxWire];
  size_t wire_len;
};

Vector vectors[64];
int vector_count = 0;

size_t parse_hex(const char* s, uint8_t* out) {
  size_t n = 0;
  while (s[0] && s[1] && s[0] != ' ' && s[0] != '|') {
    char byte[3] = {s[0], s[1], 0};
    out[n++] = static_cast<uint8_t>(strtoul(byte, nullptr, 16));
    s += 2;
  }
  return n;
}

const char* field(char* line, int index) {
  char* p = line;
  for (int i = 0; i < index; i++) {
    p = strchr(p, '|');
    if (!p) return nullptr;
    p++;
  }
  while (*p == ' ') p++;
  return p;
}

void load_vectors() {
  const char* path = getenv("KMILA_CONFORMANCE");
  if (!path) path = "../conformance/frames.txt";
  FILE* file = fopen(path, "r");
  if (!file) {
    char message[256];
    snprintf(message, sizeof message, "cannot open %s (run from firmware/ or set KMILA_CONFORMANCE)", path);
    TEST_FAIL_MESSAGE(message);
  }
  static char line[2048];
  while (fgets(line, sizeof line, file) && vector_count < 64) {
    if (line[0] == '#' || line[0] == '\n') continue;
    Vector& v = vectors[vector_count++];
    sscanf(line, "%63s", v.name);
    v.payload_len = parse_hex(field(line, 1), v.payload);
    v.crc = static_cast<uint16_t>(strtoul(field(line, 2), nullptr, 16));
    v.wire_len = parse_hex(field(line, 3), v.wire);
  }
  fclose(file);
}

void test_vectors_loaded() {
  char message[96];
  snprintf(message, sizeof message, "conformance/frames.txt has %d vectors; expected at least 17", vector_count);
  TEST_ASSERT_TRUE_MESSAGE(vector_count >= 17, message);
}

void test_crc_check_value() {
  const uint8_t check[] = {'1', '2', '3', '4', '5', '6', '7', '8', '9'};
  TEST_ASSERT_EQUAL_HEX16_MESSAGE(0x29B1, crc16(check, sizeof check), "CRC-16/CCITT-FALSE of \"123456789\" is 0x29b1");
}

void test_encode_matches_reference() {
  for (int i = 0; i < vector_count; i++) {
    const Vector& v = vectors[i];
    char message[128];
    snprintf(message, sizeof message, "%s: CRC", v.name);
    TEST_ASSERT_EQUAL_HEX16_MESSAGE(v.crc, crc16(v.payload, v.payload_len), message);
    Frame f{};
    f.type = v.payload[0];
    f.seq = v.payload[1];
    f.body_len = static_cast<uint8_t>(v.payload_len - 2);
    memcpy(f.body, v.payload + 2, f.body_len);
    uint8_t wire[kMaxWire];
    size_t n = frame_encode(f, wire);
    snprintf(message, sizeof message, "%s: wire length", v.name);
    TEST_ASSERT_EQUAL_size_t_MESSAGE(v.wire_len, n, message);
    snprintf(message, sizeof message, "%s: wire bytes", v.name);
    TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(v.wire, wire, n, message);
  }
}

void test_decode_matches_reference() {
  for (int i = 0; i < vector_count; i++) {
    const Vector& v = vectors[i];
    char message[128];
    Frame f{};
    snprintf(message, sizeof message, "%s: the reference frame does not decode", v.name);
    TEST_ASSERT_EQUAL_INT_MESSAGE(kDecoded, frame_decode(v.wire, v.wire_len - 1, f), message);
    snprintf(message, sizeof message, "%s: type", v.name);
    TEST_ASSERT_EQUAL_HEX8_MESSAGE(v.payload[0], f.type, message);
    snprintf(message, sizeof message, "%s: body length", v.name);
    TEST_ASSERT_EQUAL_size_t_MESSAGE(v.payload_len - 2, f.body_len, message);
    if (f.body_len > 0) {
      snprintf(message, sizeof message, "%s: body", v.name);
      TEST_ASSERT_EQUAL_HEX8_ARRAY_MESSAGE(v.payload + 2, f.body, f.body_len, message);
    }
  }
}

void test_flipped_bit_is_a_crc_mismatch() {
  Frame ping{kPing, 7, 0, {}};
  uint8_t wire[kMaxWire];
  size_t n = frame_encode(ping, wire);
  wire[2] ^= 0x10;
  Frame f{};
  TEST_ASSERT_EQUAL_INT_MESSAGE(kCrcMismatch, frame_decode(wire, n - 1, f), "a frame with a flipped bit must be a CRC mismatch");
}

}  // namespace

void setUp() {}
void tearDown() {}

int main() {
  UNITY_BEGIN();
  load_vectors();
  RUN_TEST(test_vectors_loaded);
  RUN_TEST(test_crc_check_value);
  RUN_TEST(test_encode_matches_reference);
  RUN_TEST(test_decode_matches_reference);
  RUN_TEST(test_flipped_bit_is_a_crc_mismatch);
  return UNITY_END();
}
