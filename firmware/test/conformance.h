// The frames of ../conformance/frames.txt (written by conformance/gen_frames.py), for the native tests that check the
// firmware against the same vectors as the host: test_proto (the codec) and test_fpga (the FPGA bodies).
// Each test includes it as "../conformance.h"; it fails the test, saying why, when the file cannot be read whole.
#pragma once
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unity.h>

#include "kmila_proto.h"

namespace conformance {

struct Vector {
  char name[64];
  uint8_t payload[kmila::kMaxRaw];  // type, seq, body (without the CRC)
  size_t payload_len;
  uint16_t crc;
  uint8_t wire[kmila::kMaxWire];
  size_t wire_len;
};

constexpr int kCapacity = 256;
inline Vector vectors[kCapacity];
inline int vector_count = 0;

inline size_t parse_hex(const char* s, uint8_t* out) {
  size_t n = 0;
  while (s[0] && s[1] && s[0] != ' ' && s[0] != '|') {
    char byte[3] = {s[0], s[1], 0};
    out[n++] = static_cast<uint8_t>(strtoul(byte, nullptr, 16));
    s += 2;
  }
  return n;
}

inline const char* field(char* line, int index) {
  char* p = line;
  for (int i = 0; i < index; i++) {
    p = strchr(p, '|');
    if (!p) return nullptr;
    p++;
  }
  while (*p == ' ') p++;
  return p;
}

// Every vector of the file (KMILA_CONFORMANCE overrides the path). More vectors than kCapacity fail the test: a vector
// left out would go untested without anyone noticing.
inline void load_vectors() {
  const char* path = getenv("KMILA_CONFORMANCE");
  if (!path) path = "../conformance/frames.txt";
  FILE* file = fopen(path, "r");
  char message[256];
  if (!file) {
    snprintf(message, sizeof message, "cannot open %s (run from firmware/ or set KMILA_CONFORMANCE)", path);
    TEST_FAIL_MESSAGE(message);
  }
  static char line[2048];
  int lineno = 0;
  while (fgets(line, sizeof line, file)) {
    lineno++;
    if (line[0] == '#' || line[0] == '\n') continue;
    if (vector_count == kCapacity) {
      fclose(file);
      snprintf(message, sizeof message, "%s:%d: more than %d vectors; raise conformance::kCapacity in firmware/test/conformance.h",
               path, lineno, kCapacity);
      TEST_FAIL_MESSAGE(message);
    }
    Vector& v = vectors[vector_count++];
    sscanf(line, "%63s", v.name);
    v.payload_len = parse_hex(field(line, 1), v.payload);
    v.crc = static_cast<uint16_t>(strtoul(field(line, 2), nullptr, 16));
    v.wire_len = parse_hex(field(line, 3), v.wire);
  }
  fclose(file);
}

// The vector of that name; fails the test, naming it, when the file has none.
inline const Vector& find(const char* name) {
  for (int i = 0; i < vector_count; i++)
    if (strcmp(vectors[i].name, name) == 0) return vectors[i];
  char message[160];
  snprintf(message, sizeof message, "conformance/frames.txt has no vector '%s' (regenerate it with conformance/gen_frames.py)", name);
  TEST_FAIL_MESSAGE(message);
  return vectors[0];  // not reached: TEST_FAIL_MESSAGE leaves the test
}

}  // namespace conformance
