// The board's links (revision 2; docs/PROTOCOLO.md): the USB serial, and up to two TCP connections on port 7269. Each
// link has its own frame assembler; a TCP link reads and writes plain frames until AUTH succeeds and signed frames
// after it. Every frame that decodes goes to handle() (main.cpp) with its link.
#include <WiFi.h>
#include <esp_random.h>
#include <lwip/sockets.h>

#include "bridge.h"
#include "kmila_auth.h"
#include "kmila_wifi_cfg.h"

namespace bridge {

namespace {

// A TCP connection that does not authenticate in this time is closed.
constexpr uint32_t kAuthTimeoutMs = 3000;
// After SET_BAUD, a valid frame at the new rate must come within this time, or the board goes back to KMILA_BAUD.
constexpr uint32_t kBaudTrialMs = 1000;
// Bytes a TCP link keeps for the network while its send buffer is full (a Wi-Fi hiccup, retransmissions).
constexpr size_t kOutboxBytes = 4096;
// A TCP link whose bytes do not move for this long is given up: the PC or the network stopped taking them. The same
// margin as a Wi-Fi session without frames (bridge.h): the radio's stalls of a few seconds recover by themselves.
constexpr uint32_t kStallMs = kWifiSessionTimeoutMs;

// What a TCP link has to send. The core's WiFiClient::write waits up to 10 × 1 s for a full send buffer, and the loop
// (the USB, the session timer, the other link) would stop meanwhile: writes go here instead and leave without
// blocking, in order, as the network takes them, once per loop pass (so the frames of a pass share packets).
struct Outbox {
  uint8_t bytes[kOutboxBytes];
  size_t len = 0;
  uint32_t moved_ms = 0;  // when bytes last left (or the box was empty)
  bool broken = false;    // full, or the socket failed: the link is closed by watch_clients()
  const char* why = nullptr;
};

struct Port {
  FrameAssembler rx;
  SignedCodec codec;  // active once AUTH succeeded (TCP)
  uint8_t challenge[kNonceBytes] = {};
  bool challenged = false;
  uint32_t opened_ms = 0;
};

Port ports[3];          // kUsb, kTcpA, kTcpB
WiFiClient clients[2];  // kTcpA, kTcpB
Outbox outboxes[2];     // kTcpA, kTcpB
WiFiServer server(kTcpPort);
bool server_on = false;
Link handling = kNoLink;  // the link whose order is being handled
uint8_t tx_seq = 0;
Authenticator authenticator(hmac_sha256);
AuthThrottle throttle;
uint32_t baud = KMILA_BAUD;
bool baud_trial = false;
uint32_t baud_trial_until = 0;

WiFiClient* client_of(Link link) { return is_tcp(link) ? &clients[link - kTcpA] : nullptr; }

// Sends what the network takes now, without waiting. False when the socket failed.
bool drain(Link link) {
  Outbox& o = outboxes[link - kTcpA];
  if (o.len == 0) {
    o.moved_ms = millis();
    return true;
  }
  const int fd = clients[link - kTcpA].fd();
  if (fd < 0) return false;
  const int n = ::send(fd, o.bytes, o.len, MSG_DONTWAIT);
  if (n < 0) return errno == EAGAIN || errno == EWOULDBLOCK;
  memmove(o.bytes, o.bytes + n, o.len - size_t(n));
  o.len -= size_t(n);
  if (n > 0) o.moved_ms = millis();
  return true;
}

void queue_tcp(Link link, const uint8_t* wire, size_t n) {
  Outbox& o = outboxes[link - kTcpA];
  if (o.broken) return;
  if (o.len + n > kOutboxBytes) {
    // A frame cannot be half-sent or skipped on a signed link: the link is done (closed by watch_clients()).
    o.broken = true;
    o.why = "the network took nothing while 4 KiB of frames waited";
    return;
  }
  memcpy(o.bytes + o.len, wire, n);
  o.len += n;  // sent by watch_clients() once per loop pass: the frames of one pass leave together
}

bool connected(Link link) {
  WiFiClient* c = client_of(link);
  return c != nullptr && c->connected();
}

void write_frame(Link link, const Frame& f) {
  uint8_t wire[kMaxSignedWire];
  Port& p = ports[link];
  size_t n = p.codec.active() ? p.codec.encode(f, wire) : frame_encode(f, wire);
  if (n == 0) {
    // The HMAC could not be computed (a broken mbedTLS): nothing goes out unsigned on a signed link.
    end_session("the board could not sign a frame");
    return;
  }
  if (link == kUsb) {
    Serial.write(wire, n);
  } else if (connected(link)) {
    queue_tcp(link, wire, n);
  }
}

Link out_link() {
  if (handling != kNoLink) return handling;
  return gate.open() ? gate.owner() : kUsb;
}

void reset_port(Link link) {
  Port& p = ports[link];
  p.rx.clear();
  p.codec.stop();
  p.challenged = false;
  if (is_tcp(link)) outboxes[link - kTcpA] = Outbox{};
}

void decoded(Link link, const Frame& f) {
  counters.frames_ok++;
  if (link == kUsb && baud_trial) baud_trial = false;  // the new rate works
  handling = link;
  handle(link, f);
  handling = kNoLink;
}

// Feeds the bytes that came on `link` to its frame assembler and handles each frame. False when handling closed the link
// (AUTH_FAILED, BYE, a bad tag): the rest of the bytes are not read.
bool take_bytes(Link link, const uint8_t* bytes, size_t n) {
  Port& p = ports[link];
  for (size_t i = 0; i < n; i++) {
    const size_t max = p.codec.active() ? kMaxSignedEncoded : kMaxEncoded;
    if (!p.rx.push(bytes[i], max)) continue;
    Frame f;
    const DecodeResult r = p.codec.active() ? p.codec.decode(p.rx.data(), p.rx.size(), f) : frame_decode(p.rx.data(), p.rx.size(), f);
    if (r == kDecoded) {
      decoded(link, f);
    } else if (r == kCrcMismatch) {
      counters.frames_bad_crc++;
      handling = link;
      ack(0, kBadCrc);
      handling = kNoLink;
    } else if (r == kBadTag) {
      // Altered, injected or repeated on the network: the session cannot be trusted any more.
      counters.bad_tags++;
      DEBUG_LOG(2, "frame #%lu on Wi-Fi does not carry the session's tag: closing the connection",
                (unsigned long)p.codec.received());
      if (gate.owner() == link) end_session("a frame with a bad tag");
      else close_link(link);
      return false;
    }
    if (is_tcp(link) && !connected(link)) return false;  // the order closed it (AUTH_FAILED, BYE)
  }
  return true;
}

// Reads what `in` has, a block at a time (a call per byte costs an lwIP ioctl on a TCP link).
template <typename In>
void read_link(Link link, In& in) {
  uint8_t chunk[256];
  for (int avail; (avail = in.available()) > 0;) {
    const int n = int(in.read(chunk, size_t(avail) < sizeof chunk ? size_t(avail) : sizeof chunk));
    if (n <= 0 || !take_bytes(link, chunk, size_t(n))) return;
  }
}

void accept_clients() {
  if (!server_on) return;
  WiFiClient c = server.accept();
  if (!c) return;
  for (Link link : {kTcpA, kTcpB}) {
    if (connected(link)) continue;
    clients[link - kTcpA] = c;
    clients[link - kTcpA].setNoDelay(true);  // no Nagle: one frame is often all there is to send
    reset_port(link);
    ports[link].opened_ms = millis();
    DEBUG_LOG(1, "TCP connection from %s", c.remoteIP().toString().c_str());
    return;
  }
  c.stop();  // two connections already: a third gets nothing
}

void watch_clients() {
  for (Link link : {kTcpA, kTcpB}) {
    WiFiClient& c = clients[link - kTcpA];
    const bool owner = gate.owner() == link;
    Outbox& o = outboxes[link - kTcpA];
    if (c && !o.broken && !drain(link)) {
      o.broken = true;
      o.why = "the connection failed while sending";
    }
    if (c && !o.broken && o.len > 0 && millis() - o.moved_ms > kStallMs) {
      o.broken = true;
      o.why = "the network took nothing for 15 s";
    }
    if (o.broken) {
      const char* why = o.why;
      o.broken = false;  // close_link() empties it; the LOG below must not land in it again
      if (owner) end_session(why);
      else close_link(link);
      DEBUG_LOG(2, "TCP connection closed: %s", why);
      continue;
    }
    if (owner && !c.connected()) {
      end_session("the Wi-Fi connection closed");
      continue;
    }
    if (!owner && c && !ports[link].codec.active() && millis() - ports[link].opened_ms > kAuthTimeoutMs) {
      DEBUG_LOG(2, "TCP connection without AUTH for %lu ms: closed", (unsigned long)kAuthTimeoutMs);
      close_link(link);
    }
  }
}

bool baud_supported(uint32_t b) { return b == 115200 || b == 230400 || b == 460800 || b == 921600; }

}  // namespace

uint8_t next_seq() { return tx_seq++; }

void send_to(Link link, uint8_t type, uint8_t seq, const uint8_t* body, uint8_t len) {
  Frame f;
  f.type = type;
  f.seq = seq;
  f.body_len = len;
  if (len) memcpy(f.body, body, len);
  write_frame(link, f);
}

void send(uint8_t type, uint8_t seq, const uint8_t* body, uint8_t len) { send_to(out_link(), type, seq, body, len); }

void ack(uint8_t order_seq, AckStatus status) {
  const uint8_t body[2] = {order_seq, status};
  send(kAck, next_seq(), body, 2);
}

#if KMILA_VARIANT_DEBUG
void log_line(uint8_t level, const char* text) {
  uint8_t body[2 + 200];
  size_t n = strnlen(text, 200);
  body[0] = level;
  body[1] = uint8_t(n);
  memcpy(body + 2, text, n);
  send(kLog, next_seq(), body, uint8_t(2 + n));
}
#endif

bool link_authenticated(Link link) { return is_tcp(link) && ports[link].codec.active(); }

const uint8_t* new_challenge(Link link) {
  Port& p = ports[link];
  esp_fill_random(p.challenge, kNonceBytes);  // true random while the radio is on (it is: this is a TCP link)
  p.challenged = true;
  return p.challenge;
}

void auth(Link link, const Frame& f) {
  if (f.body_len != kNonceBytes + kTagBytes) return ack(f.seq, kBadLength);
  Port& p = ports[link];
  const uint32_t now = millis();
  const char* why = nullptr;
  int pc = -1;
  if (!p.challenged) why = "no HELLO came first on this connection (its challenge is needed)";
  else if (!throttle.allowed(now)) why = "3 failed AUTH in a row: the next one waits 1 s";
  else if ((pc = authenticator.find(paired_pcs(), p.challenge, f.body, f.body + kNonceBytes)) < 0)
    why = "no PC paired with the board has that key (pair it again over USB)";
  p.challenged = false;  // one AUTH per challenge
  uint8_t tag[kTagBytes], session_key[kTagBytes];
  if (why == nullptr) {
    const uint8_t* key = paired_pcs().at(size_t(pc)).key;
    if (!authenticator.board_tag(key, p.challenge, f.body, tag) || !authenticator.session_key(key, p.challenge, f.body, session_key))
      why = "the board could not compute its HMAC";
  }
  if (why != nullptr) {
    throttle.failed(now);
    DEBUG_LOG(2, "AUTH refused on Wi-Fi: %s", why);
    ack(f.seq, kAuthFailed);
    close_link(link);
    return;
  }
  throttle.succeeded();
  send(kAuthOk, f.seq, tag, kTagBytes);  // the last plain frame of this connection
  p.codec.start(&authenticator, session_key, kDirBoard);
  gate.take(link, now);
  wifi_session(true);
  DEBUG_LOG(1, "Wi-Fi session for «%s»", paired_pcs().at(size_t(pc)).name);
}

void close_link(Link link) {
  WiFiClient* c = client_of(link);
  if (c == nullptr) return;
  drain(link);  // a last ACK (AUTH_FAILED) leaves if the network takes it now; nothing waits for it
  c->flush();
  c->stop();
  reset_port(link);
}

void tcp_server(bool on) {
  if (on == server_on) return;
  if (on) {
    server.begin();
    server.setNoDelay(true);
  } else {
    if (is_tcp(gate.owner())) end_session("the board lost or left its Wi-Fi network");
    for (Link link : {kTcpA, kTcpB}) close_link(link);
    server.end();
  }
  server_on = on;
}

void set_baud(const Frame& f) {
  if (f.body_len != 4) return ack(f.seq, kBadLength);
  const uint32_t b = get_u32(f.body);
  if (!baud_supported(b) || b > kMaxBaud) {
    DEBUG_LOG(2, "SET_BAUD %lu: the board takes 115200, 230400, 460800 or 921600", (unsigned long)b);
    return ack(f.seq, kBadArgument);
  }
  ack(f.seq, kOk);  // at the old rate
  Serial.flush();
  Serial.updateBaudRate(b);
  baud = b;
  baud_trial = b != KMILA_BAUD;
  baud_trial_until = millis() + kBaudTrialMs;
}

void usb_default_baud() {
  baud_trial = false;
  if (baud == KMILA_BAUD) return;
  Serial.flush();
  Serial.updateBaudRate(KMILA_BAUD);
  baud = KMILA_BAUD;
}

void links_begin() {
  // 1 KiB of receive buffer (Arduino's default is 256 B): the PC sends many WRITEs in one USB transfer.
  Serial.setRxBufferSize(1024);
  Serial.begin(KMILA_BAUD);
}

void links_poll() {
  read_link(kUsb, Serial);
  accept_clients();
  for (Link link : {kTcpA, kTcpB})
    if (connected(link)) read_link(link, clients[link - kTcpA]);
  watch_clients();
}

void links_loop() {
  if (baud_trial && int32_t(millis() - baud_trial_until) > 0) {
    // Nothing valid came at the new rate: back to the one every host starts with.
    usb_default_baud();
    DEBUG_LOG(2, "no valid frame within %lu ms at the new baud rate: back to %lu", (unsigned long)kBaudTrialMs,
              (unsigned long)KMILA_BAUD);
  }
}

}  // namespace bridge
