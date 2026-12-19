#include "kmila_link.h"

#include <string.h>

namespace kmila {

bool usb_only(uint8_t type) {
  switch (type) {
    case kWifiScan:
    case kWifiConfig:
    case kWifiStatus:
    case kWifiForget:
    case kPair:
    case kUnpair:
    case kSetBaud:
    case kWifiDrop:
      return true;
    default:
      return false;
  }
}

void FrameAssembler::clear() {
  len_ = 0;
  overflow_ = false;
  done_ = false;
}

bool FrameAssembler::push(uint8_t b, size_t max_len) {
  if (done_) clear();
  if (b != 0) {
    if (len_ < max_len && len_ < sizeof buf_) buf_[len_++] = b;
    else overflow_ = true;
    return false;
  }
  if (len_ == 0 || overflow_) {
    clear();
    return false;
  }
  done_ = true;
  return true;
}

uint8_t SessionGate::hello_state(Link link, bool authenticated) const {
  const bool busy = owner_ != kNoLink && owner_ != link;
  uint8_t state = 0;
  if (busy) state |= kLinkBusy | (is_tcp(owner_) ? kLinkOwnerWifi : 0);
  if (is_tcp(link) && !authenticated && !busy) state |= kLinkNeedsAuth;
  return state;
}

AckStatus SessionGate::admit(Link link, bool authenticated, uint8_t type) const {
  const bool tcp = is_tcp(link);
  if (tcp && usb_only(type)) return kUsbOnly;
  if (!tcp && type == kAuth) return kNotSupported;
  if (tcp && !authenticated && type != kHello && type != kAuth) return kAuthRequired;
  if (type == kHello) return kOk;  // the handler opens the session or says it is busy
  if (type == kAuth) return owner_ != kNoLink && owner_ != link ? kBusy : kOk;
  // Read-only or test orders a USB host may send while another link has the session.
  if (type == kWifiStatus || type == kWifiDrop) return kOk;
  if (owner_ == link) return kOk;
  return owner_ == kNoLink ? kNoSession : kBusy;
}

void SessionGate::take(Link link, uint32_t now_ms) {
  owner_ = link;
  last_ms_ = now_ms;
}

bool PairingTable::name_valid(const uint8_t* name, size_t len) {
  if (len == 0 || len > kMaxPairedName) return false;
  for (size_t i = 0; i < len; i++) {
    const uint8_t c = name[i];
    const bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
    if (!ok) return false;
  }
  return true;
}

int PairingTable::find(const uint8_t* name, size_t len) const {
  for (size_t i = 0; i < count_; i++)
    if (strlen(pcs_[i].name) == len && memcmp(pcs_[i].name, name, len) == 0) return int(i);
  return -1;
}

AckStatus PairingTable::add(const uint8_t* name, size_t name_len, const uint8_t* key) {
  if (!name_valid(name, name_len)) return kBadArgument;
  int i = find(name, name_len);
  if (i < 0) {
    if (count_ == kMaxPaired) return kPairingFull;
    i = int(count_++);
    memcpy(pcs_[i].name, name, name_len);
    pcs_[i].name[name_len] = 0;
  }
  memcpy(pcs_[i].key, key, kPairingKeyBytes);
  return kOk;
}

bool PairingTable::remove(const uint8_t* name, size_t name_len) {
  if (name_len == 0) {
    const bool had = count_ > 0;
    count_ = 0;
    return had;
  }
  const int i = find(name, name_len);
  if (i < 0) return false;
  for (size_t j = size_t(i); j + 1 < count_; j++) pcs_[j] = pcs_[j + 1];
  count_--;
  return true;
}

size_t PairingTable::serialize(uint8_t* out) const {
  size_t n = 0;
  out[n++] = uint8_t(count_);
  for (size_t i = 0; i < count_; i++) {
    const size_t len = strlen(pcs_[i].name);
    out[n++] = uint8_t(len);
    memcpy(out + n, pcs_[i].name, len);
    n += len;
    memcpy(out + n, pcs_[i].key, kPairingKeyBytes);
    n += kPairingKeyBytes;
  }
  return n;
}

bool PairingTable::deserialize(const uint8_t* in, size_t len) {
  count_ = 0;
  if (len == 0 || in[0] > kMaxPaired) return false;
  size_t at = 1;
  for (size_t i = 0; i < in[0]; i++) {
    if (at >= len) return false;
    const size_t name_len = in[at++];
    if (at + name_len + kPairingKeyBytes > len || add(in + at, name_len, in + at + name_len) != kOk) {
      count_ = 0;
      return false;
    }
    at += name_len + kPairingKeyBytes;
  }
  return at == len;
}

bool same_bytes(const uint8_t* a, const uint8_t* b, size_t n) {
  uint8_t diff = 0;
  for (size_t i = 0; i < n; i++) diff |= uint8_t(a[i] ^ b[i]);
  return diff == 0;
}

bool Authenticator::labelled(const uint8_t* key, const char* label, const uint8_t* a, const uint8_t* b, uint8_t* out) const {
  uint8_t data[16 + 2 * kNonceBytes];
  const size_t l = strlen(label);
  memcpy(data, label, l);
  memcpy(data + l, a, kNonceBytes);
  memcpy(data + l + kNonceBytes, b, kNonceBytes);
  return hmac_(key, kPairingKeyBytes, data, l + 2 * kNonceBytes, out);
}

bool Authenticator::host_tag(const uint8_t* key, const uint8_t* nonce_b, const uint8_t* nonce_h, uint8_t* out) const {
  return labelled(key, "kmila-auth-h", nonce_b, nonce_h, out);
}

bool Authenticator::board_tag(const uint8_t* key, const uint8_t* nonce_b, const uint8_t* nonce_h, uint8_t* out) const {
  return labelled(key, "kmila-auth-b", nonce_h, nonce_b, out);
}

bool Authenticator::session_key(const uint8_t* key, const uint8_t* nonce_b, const uint8_t* nonce_h, uint8_t* out) const {
  return labelled(key, "kmila-session", nonce_b, nonce_h, out);
}

int Authenticator::find(const PairingTable& pcs, const uint8_t* nonce_b, const uint8_t* nonce_h, const uint8_t* tag) const {
  int found = -1;
  for (size_t i = 0; i < pcs.count(); i++) {  // every key is tried: the time does not say which one matched
    uint8_t expected[kTagBytes];
    if (host_tag(pcs.at(i).key, nonce_b, nonce_h, expected) && same_bytes(expected, tag, kTagBytes) && found < 0)
      found = int(i);
  }
  return found;
}

bool Authenticator::frame_tag(const uint8_t* session_key, uint8_t dir, uint32_t n, const uint8_t* raw, size_t len,
                              uint8_t* out) const {
  uint8_t data[5 + kMaxRaw];
  data[0] = dir;
  for (int b = 0; b < 4; b++) data[1 + b] = uint8_t(n >> (8 * b));
  memcpy(data + 5, raw, len);
  uint8_t full[kTagBytes];
  if (!hmac_(session_key, kTagBytes, data, 5 + len, full)) return false;
  memcpy(out, full, kFrameTagBytes);
  return true;
}

void SignedCodec::start(const Authenticator* auth, const uint8_t* session_key, uint8_t sends) {
  auth_ = auth;
  memcpy(key_, session_key, kTagBytes);
  sends_ = sends;
  receives_ = sends == kDirBoard ? kDirHost : kDirBoard;
  sent_ = received_ = 0;
  active_ = true;
}

size_t SignedCodec::encode(const Frame& f, uint8_t* out) {
  uint8_t block[kMaxRaw + kFrameTagBytes];
  const size_t n = frame_raw(f, block);
  if (!auth_->frame_tag(key_, sends_, sent_, block, n, block + n)) return 0;
  sent_++;
  size_t e = cobs_encode(block, n + kFrameTagBytes, out);
  out[e++] = 0;
  return e;
}

DecodeResult SignedCodec::decode(const uint8_t* encoded, size_t len, Frame& f) {
  if (len > kMaxSignedEncoded) return kTooLong;
  uint8_t block[kMaxSignedEncoded];
  const int n = cobs_decode(encoded, len, block);
  if (n < 0) return kBadCobs;
  if (size_t(n) < 4 + kFrameTagBytes) return kTooShort;
  const size_t raw_len = size_t(n) - kFrameTagBytes;
  uint8_t expected[kFrameTagBytes];
  if (!auth_->frame_tag(key_, receives_, received_, block, raw_len, expected) ||
      !same_bytes(expected, block + raw_len, kFrameTagBytes))
    return kBadTag;
  received_++;
  return frame_from_raw(block, raw_len, f);
}

}  // namespace kmila
