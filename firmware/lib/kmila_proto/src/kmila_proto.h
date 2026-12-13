// Kmila board protocol v0, revision 1 (docs/PROTOCOLO.md): CRC-16/CCITT-FALSE, COBS, frames and message ids.
// Plain C++ without Arduino headers, so it is tested natively (pio test -e native) against conformance/frames.txt.
#pragma once
#include <stddef.h>
#include <stdint.h>

namespace kmila {

constexpr uint8_t kProtocolVersion = 0;
constexpr size_t kMaxBody = 250;
constexpr size_t kMaxRaw = 2 + kMaxBody + 2;       // type, seq, body, crc
constexpr size_t kMaxEncoded = kMaxRaw + 2;        // COBS adds one byte per 254, plus the first code
constexpr size_t kMaxWire = kMaxEncoded + 1;       // trailing 0x00

enum MessageType : uint8_t {
  kHello = 0x01, kConfigPin = 0x02, kWrite = 0x03, kReset = 0x04, kPing = 0x05,
  // Revision 1 (board clock and displays).
  kClockStart = 0x06, kClockDone = 0x07, kClockStop = 0x08,
  kDisplayConfig = 0x09, kDisplayDigits = 0x0A, kDisplayFeed = 0x0B,
  kHelloReply = 0x81, kAck = 0x82, kInput = 0x83, kLog = 0x84, kStats = 0x85, kPong = 0x86,
  // Revision 1.
  kClock = 0x87, kDisplayTrace = 0x88,
};

enum AckStatus : uint8_t {
  kOk = 0, kBadCrc = 1, kUnknownType = 2, kBadLength = 3, kPinNotAllowed = 4,
  kPinNotOutput = 5, kVersionMismatch = 6, kBadArgument = 7,
  // Revision 1.
  kPinInUse = 8, kBadFrequency = 9, kClockRunning = 10, kNotSupported = 11,
  // Any order but HELLO with no session (the board restarted or timed out): the host must start again.
  kNoSession = 12,
};

// Capabilities a board announces after its id in HELLO_REPLY (revision 1).
enum Capability : uint8_t {
  kCapClockTimer = 1 << 0, kCapClockPin = 1 << 1, kCapDisplay = 1 << 2, kCapDisplayTrace = 1 << 3,
};

enum ClockSource : uint8_t { kClockFromTimer = 0, kClockFromPin = 1 };

// DISPLAY_CONFIG flags (revision 1).
enum DisplayFlag : uint8_t {
  kSegmentsActiveLow = 1 << 0, kDigitsActiveLow = 1 << 1, kPersistence = 1 << 2, kTrace = 1 << 3,
};

constexpr uint8_t kNoPin = 0xFF;
constexpr size_t kInputBodyRev0 = 6;
constexpr size_t kInputBodyRev1 = 11;
constexpr size_t kClockStartBody = 17;
constexpr size_t kClockBody = 24;

enum PinMode : uint8_t { kModeInput = 0, kModeInputPullUp = 1, kModeInputPullDown = 2, kModeOutput = 3 };

uint16_t crc16(const uint8_t* data, size_t len);

// Encodes len bytes into out (room for len + len/254 + 1); returns the encoded length, without the 0x00.
size_t cobs_encode(const uint8_t* data, size_t len, uint8_t* out);

// Decodes one block (without its 0x00) into out (room for len); returns the decoded length, or -1 if invalid.
int cobs_decode(const uint8_t* data, size_t len, uint8_t* out);

struct Frame {
  uint8_t type;
  uint8_t seq;
  uint8_t body_len;
  uint8_t body[kMaxBody];
};

// Writes the frame as sent (COBS(type seq body crc) 0x00) into out (kMaxWire bytes); returns its length.
size_t frame_encode(const Frame& f, uint8_t* out);

enum DecodeResult { kDecoded, kBadCobs, kTooShort, kCrcMismatch, kTooLong };

// Decodes one block (without its 0x00).
DecodeResult frame_decode(const uint8_t* encoded, size_t len, Frame& f);

}  // namespace kmila
