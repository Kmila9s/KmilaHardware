#include "kmila_proto.h"

#include <string.h>

namespace kmila {

uint16_t crc16(const uint8_t* data, size_t len) {
  uint16_t crc = 0xFFFF;
  for (size_t i = 0; i < len; i++) {
    crc ^= static_cast<uint16_t>(data[i]) << 8;
    for (int b = 0; b < 8; b++) crc = (crc & 0x8000) ? static_cast<uint16_t>((crc << 1) ^ 0x1021) : static_cast<uint16_t>(crc << 1);
  }
  return crc;
}

size_t cobs_encode(const uint8_t* data, size_t len, uint8_t* out) {
  size_t code_at = 0, w = 1;
  uint8_t code = 1;
  for (size_t i = 0; i < len; i++) {
    if (data[i] == 0) {
      out[code_at] = code;
      code_at = w++;
      code = 1;
      continue;
    }
    out[w++] = data[i];
    if (++code == 0xFF) {
      out[code_at] = code;
      code_at = w++;
      code = 1;
    }
  }
  out[code_at] = code;
  return w;
}

int cobs_decode(const uint8_t* data, size_t len, uint8_t* out) {
  size_t i = 0, w = 0;
  while (i < len) {
    uint8_t code = data[i];
    if (code == 0 || i + code > len) return -1;
    for (uint8_t j = 1; j < code; j++) {
      if (data[i + j] == 0) return -1;
      out[w++] = data[i + j];
    }
    i += code;
    if (code != 0xFF && i < len) out[w++] = 0;
  }
  return static_cast<int>(w);
}

size_t frame_raw(const Frame& f, uint8_t* raw) {
  raw[0] = f.type;
  raw[1] = f.seq;
  memcpy(raw + 2, f.body, f.body_len);
  size_t n = 2 + f.body_len;
  uint16_t crc = crc16(raw, n);
  raw[n++] = static_cast<uint8_t>(crc & 0xFF);
  raw[n++] = static_cast<uint8_t>(crc >> 8);
  return n;
}

size_t frame_encode(const Frame& f, uint8_t* out) {
  uint8_t raw[kMaxRaw];
  size_t e = cobs_encode(raw, frame_raw(f, raw), out);
  out[e++] = 0;
  return e;
}

DecodeResult frame_from_raw(const uint8_t* raw, size_t n, Frame& f) {
  if (n < 4) return kTooShort;
  if (n > kMaxRaw) return kTooLong;
  uint16_t expected = crc16(raw, n - 2);
  uint16_t received = static_cast<uint16_t>(raw[n - 2] | (raw[n - 1] << 8));
  if (expected != received) return kCrcMismatch;
  f.type = raw[0];
  f.seq = raw[1];
  f.body_len = static_cast<uint8_t>(n - 4);
  memcpy(f.body, raw + 2, f.body_len);
  return kDecoded;
}

DecodeResult frame_decode(const uint8_t* encoded, size_t len, Frame& f) {
  if (len > kMaxEncoded) return kTooLong;
  uint8_t raw[kMaxEncoded];
  int n = cobs_decode(encoded, len, raw);
  if (n < 0) return kBadCobs;
  return frame_from_raw(raw, static_cast<size_t>(n), f);
}

}  // namespace kmila
