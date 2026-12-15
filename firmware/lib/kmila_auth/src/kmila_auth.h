// HMAC-SHA256 over the PSA Crypto API's SHA-256: on the ESP32 the one of ESP-IDF (mbedTLS 4 / TF-PSA-Crypto), on the
// PC the system's libmbedcrypto (pio test -e native_crypto). PSA is the public API of both (mbedTLS 4 made
// mbedtls_md_hmac private). The only crypto code of the firmware; lib/kmila_link receives it as a function.
#pragma once
#include <stddef.h>
#include <stdint.h>

namespace kmila {

// False if PSA fails (it did not start, or refused the key): the caller must then treat the tag as not matching.
bool hmac_sha256(const uint8_t* key, size_t key_len, const uint8_t* data, size_t len, uint8_t* out);

}  // namespace kmila
