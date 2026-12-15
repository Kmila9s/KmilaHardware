#include "kmila_auth.h"

#include <psa/crypto.h>
#include <string.h>

namespace kmila {

namespace {

constexpr size_t kBlock = 64;  // SHA-256's block: HMAC pads the key to it (RFC 2104)

// HMAC (RFC 2104) over PSA's SHA-256, with the two padded-key states computed once per key and cloned for each
// message. A Wi-Fi session tags every frame with the same key; measured on the ESP32 (2026-12-14, 14-byte message):
// psa_mac_compute 177 us (256 us importing the key each time), this 81 us, one SHA-256 32 us. test_auth checks it
// against Python's hmac (conformance/auth.txt) on the PC and on the board.
struct PreparedKey {
  uint8_t bytes[kBlock];
  size_t len = 0;
  psa_hash_operation_t inner = PSA_HASH_OPERATION_INIT;
  psa_hash_operation_t outer = PSA_HASH_OPERATION_INIT;
  bool valid = false;
} prepared;

bool absorb_pad(psa_hash_operation_t& op, const uint8_t* key, size_t key_len, uint8_t pad_byte) {
  uint8_t pad[kBlock];
  memset(pad, pad_byte, sizeof pad);
  for (size_t i = 0; i < key_len; i++) pad[i] ^= key[i];
  const bool ok = psa_hash_setup(&op, PSA_ALG_SHA_256) == PSA_SUCCESS && psa_hash_update(&op, pad, sizeof pad) == PSA_SUCCESS;
  memset(pad, 0, sizeof pad);
  return ok;
}

bool prepare(const uint8_t* key, size_t key_len) {
  if (prepared.valid && prepared.len == key_len && memcmp(prepared.bytes, key, key_len) == 0) return true;
  psa_hash_abort(&prepared.inner);
  psa_hash_abort(&prepared.outer);
  prepared.valid = false;
  if (!absorb_pad(prepared.inner, key, key_len, 0x36) || !absorb_pad(prepared.outer, key, key_len, 0x5c)) return false;
  memcpy(prepared.bytes, key, key_len);
  prepared.len = key_len;
  prepared.valid = true;
  return true;
}

// Clones a prepared state, adds data and finishes; false (and nothing left open) on any PSA error.
bool finish_from(const psa_hash_operation_t& base, const uint8_t* data, size_t len, uint8_t* out) {
  psa_hash_operation_t op = PSA_HASH_OPERATION_INIT;
  size_t written = 0;
  if (psa_hash_clone(&base, &op) != PSA_SUCCESS) return false;
  if (psa_hash_update(&op, data, len) != PSA_SUCCESS || psa_hash_finish(&op, out, 32, &written) != PSA_SUCCESS) {
    psa_hash_abort(&op);
    return false;
  }
  return written == 32;
}

}  // namespace

bool hmac_sha256(const uint8_t* key, size_t key_len, const uint8_t* data, size_t len, uint8_t* out) {
  static bool ready = false;  // psa_crypto_init may run more than once; once it succeeded, it is not asked again
  if (!ready) ready = psa_crypto_init() == PSA_SUCCESS;
  // The protocol's keys are 32 bytes. One longer than a block would have to be hashed first (RFC 2104): refused.
  if (!ready || key_len == 0 || key_len > kBlock || !prepare(key, key_len)) return false;
  uint8_t inner[32];
  return finish_from(prepared.inner, data, len, inner) && finish_from(prepared.outer, inner, sizeof inner, out);
}

}  // namespace kmila
