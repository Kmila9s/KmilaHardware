// Links and sessions of protocol revision 2 (docs/PROTOCOLO.md, «Una sesión a la vez» and «Seguridad»): frames split
// per link, which link owns the session and what each order may do, the PCs paired with the board, AUTH and the
// signed frames of a TCP session. Plain C++ with the HMAC injected, so it is tested natively (pio test -e native) and
// against conformance/auth.txt with mbedTLS (pio test -e native_crypto, and on the board).
#pragma once
#include <stddef.h>
#include <stdint.h>

#include "kmila_proto.h"

namespace kmila {

// HMAC-SHA256 of data with key into out (32 bytes); false if it could not be computed (then nothing matches).
using HmacSha256 = bool (*)(const uint8_t* key, size_t key_len, const uint8_t* data, size_t len, uint8_t* out);

// The links a board serves: its USB serial and up to two TCP connections (the second one only learns it is busy).
enum Link : uint8_t { kUsb = 0, kTcpA = 1, kTcpB = 2, kNoLink = 0xFF };
constexpr bool is_tcp(Link link) { return link == kTcpA || link == kTcpB; }

// Orders that travel only over USB: Wi-Fi settings, pairing, baud (revision 2).
bool usb_only(uint8_t type);

// The bytes of one link, split into blocks at each 0x00. A block longer than the limit is dropped up to the next 0x00.
class FrameAssembler {
 public:
  // Feeds one byte; true when it completed a block (data()/size() until the next push).
  bool push(uint8_t b, size_t max_len);
  const uint8_t* data() const { return buf_; }
  size_t size() const { return len_; }
  void clear();

 private:
  uint8_t buf_[kMaxSignedEncoded];
  size_t len_ = 0;
  bool overflow_ = false;
  bool done_ = false;
};

// Which link owns the board's session and what an order from each link gets (docs/PROTOCOLO.md).
class SessionGate {
 public:
  Link owner() const { return owner_; }
  bool open() const { return owner_ != kNoLink; }
  // The link byte of a HELLO_REPLY sent on link (busy, owner over Wi-Fi, needs AUTH).
  uint8_t hello_state(Link link, bool authenticated) const;
  // kOk to handle an order of `type` from `link`; otherwise the status to answer.
  AckStatus admit(Link link, bool authenticated, uint8_t type) const;
  void take(Link link, uint32_t now_ms);
  void touch(uint32_t now_ms) { last_ms_ = now_ms; }
  bool expired(uint32_t now_ms, uint32_t timeout_ms) const { return open() && now_ms - last_ms_ > timeout_ms; }
  void end() { owner_ = kNoLink; }

 private:
  Link owner_ = kNoLink;
  uint32_t last_ms_ = 0;
};

constexpr size_t kMaxPairedName = 16;
constexpr size_t kMaxPaired = 4;

struct PairedPc {
  char name[kMaxPairedName + 1];
  uint8_t key[kPairingKeyBytes];
};

// The PCs paired with the board (at most 4), and their bytes for the NVS.
class PairingTable {
 public:
  static constexpr size_t kBlobBytes = 1 + kMaxPaired * (1 + kMaxPairedName + kPairingKeyBytes);
  size_t count() const { return count_; }
  const PairedPc& at(size_t i) const { return pcs_[i]; }
  // Remembers key for name (the same name replaces its key): kOk, kBadArgument (name) or kPairingFull.
  AckStatus add(const uint8_t* name, size_t name_len, const uint8_t* key);
  // Forgets name; name_len 0 forgets every PC. False when no PC had that name.
  bool remove(const uint8_t* name, size_t name_len);
  void clear() { count_ = 0; }
  size_t serialize(uint8_t* out) const;  // kBlobBytes at most
  bool deserialize(const uint8_t* in, size_t len);
  static bool name_valid(const uint8_t* name, size_t len);

 private:
  int find(const uint8_t* name, size_t len) const;
  PairedPc pcs_[kMaxPaired];
  size_t count_ = 0;
};

// After 3 failed AUTH in a row, the next AUTH within 1 s is refused without trying the keys.
class AuthThrottle {
 public:
  bool allowed(uint32_t now_ms) const { return failures_ < 3 || now_ms - last_ms_ >= 1000; }
  void failed(uint32_t now_ms) {
    if (failures_ < 255) failures_++;
    last_ms_ = now_ms;
  }
  void succeeded() { failures_ = 0; }

 private:
  uint8_t failures_ = 0;
  uint32_t last_ms_ = 0;
};

// Compares in constant time.
bool same_bytes(const uint8_t* a, const uint8_t* b, size_t n);

// The arithmetic of AUTH and of signed frames (same formulas as the host's LinkAuth and gen_frames.py).
class Authenticator {
 public:
  explicit Authenticator(HmacSha256 hmac) : hmac_(hmac) {}
  // The paired PC whose key gives host_tag over these nonces, or -1.
  int find(const PairingTable& pcs, const uint8_t* nonce_b, const uint8_t* nonce_h, const uint8_t* host_tag) const;
  // Each returns false if the HMAC could not be computed: the caller then refuses (never a default tag).
  bool host_tag(const uint8_t* key, const uint8_t* nonce_b, const uint8_t* nonce_h, uint8_t* out) const;
  bool board_tag(const uint8_t* key, const uint8_t* nonce_b, const uint8_t* nonce_h, uint8_t* out) const;
  bool session_key(const uint8_t* key, const uint8_t* nonce_b, const uint8_t* nonce_h, uint8_t* out) const;
  // First 8 bytes of HMAC(session_key, dir | n (u32 LE) | raw).
  bool frame_tag(const uint8_t* session_key, uint8_t dir, uint32_t n, const uint8_t* raw, size_t len, uint8_t* out) const;

 private:
  bool labelled(const uint8_t* key, const char* label, const uint8_t* a, const uint8_t* b, uint8_t* out) const;
  HmacSha256 hmac_;
};

constexpr uint8_t kDirHost = 'H';
constexpr uint8_t kDirBoard = 'B';

// One side of a signed session: it signs what it sends with `sends` and checks what it receives with the other.
class SignedCodec {
 public:
  void start(const Authenticator* auth, const uint8_t* session_key, uint8_t sends);
  void stop() { active_ = false; }
  bool active() const { return active_; }
  // COBS(raw | tag8) 0x00 into out (kMaxSignedWire bytes); returns its length, 0 if the tag could not be computed.
  size_t encode(const Frame& f, uint8_t* out);
  // kDecoded, kBadTag, or a decoding error. A bad tag does not advance the counter: the session must end.
  DecodeResult decode(const uint8_t* encoded, size_t len, Frame& f);
  uint32_t sent() const { return sent_; }
  uint32_t received() const { return received_; }

 private:
  const Authenticator* auth_ = nullptr;
  uint8_t key_[kTagBytes];
  uint8_t sends_ = kDirBoard;
  uint8_t receives_ = kDirHost;
  uint32_t sent_ = 0;
  uint32_t received_ = 0;
  bool active_ = false;
};

}  // namespace kmila
