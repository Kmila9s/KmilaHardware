// Kmila board protocol v0, revision 3 (docs/PROTOCOLO.md): CRC-16/CCITT-FALSE, COBS, frames and message ids.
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
  // Revision 2 (Wi-Fi, pairing, signed sessions, baud). WIFI_*, PAIR, UNPAIR and SET_BAUD travel only over USB;
  // AUTH only over TCP; WIFI_DROP only in the debug variant.
  kWifiScan = 0x0C, kWifiConfig = 0x0D, kWifiStatus = 0x0E, kWifiForget = 0x0F, kPair = 0x10, kUnpair = 0x11,
  kAuth = 0x12, kSetBaud = 0x13, kWifiDrop = 0x14,
  // Revision 2, any link: the sender ends its session now (pins to input) instead of going quiet for 3 s.
  kBye = 0x15,
  // Revision 3 (the virtual FPGA on the board, «FPGA en la placa»); FPGA_WATCH only in the debug variant.
  kFpgaLoadBegin = 0x16, kFpgaLoad = 0x17, kFpgaLoadEnd = 0x18, kFpgaRun = 0x19, kFpgaStop = 0x1A, kFpgaStatus = 0x1B,
  kFpgaAutorun = 0x1C, kFpgaErase = 0x1D, kFpgaWatch = 0x1E,
  // Revision 5 (firmware 0.7.0, HW-E7): the stream of a run recorded (FPGA_RUN with its byte «record»).
  kFpgaRecordRead = 0x1F,
  kHelloReply = 0x81, kAck = 0x82, kInput = 0x83, kLog = 0x84, kStats = 0x85, kPong = 0x86,
  // Revision 1.
  kClock = 0x87, kDisplayTrace = 0x88,
  // Revision 2.
  kWifiScanReply = 0x89, kWifiStatusReply = 0x8A, kAuthOk = 0x8B,
  // Revision 3.
  kFpgaStatusReply = 0x8C, kFpgaWatchReply = 0x8D,
  // Revision 5.
  kFpgaRecordReply = 0x8E,
};

enum AckStatus : uint8_t {
  kOk = 0, kBadCrc = 1, kUnknownType = 2, kBadLength = 3, kPinNotAllowed = 4,
  kPinNotOutput = 5, kVersionMismatch = 6, kBadArgument = 7,
  // Revision 1.
  kPinInUse = 8, kBadFrequency = 9, kClockRunning = 10, kNotSupported = 11,
  // Any order but HELLO with no session (the board restarted or timed out): the host must start again.
  kNoSession = 12,
  // Revision 2.
  kBusy = 13, kAuthRequired = 14, kAuthFailed = 15, kUsbOnly = 16, kWifiBadConfig = 17, kPairingFull = 18,
  // Revision 3: the detail of each is the problem in FPGA_STATUS_REPLY.
  kFpgaRunning = 19, kBitstreamBad = 20, kBitstreamTooBig = 21, kFpgaEmpty = 22, kFpgaStorage = 23,
};

// Capabilities a board announces after its id in HELLO_REPLY (revision 1).
enum Capability : uint8_t {
  kCapClockTimer = 1 << 0, kCapClockPin = 1 << 1, kCapDisplay = 1 << 2, kCapDisplayTrace = 1 << 3,
  // Revision 2.
  kCapWifi = 1 << 4, kCapAccessPoint = 1 << 5, kCapBaudSwitch = 1 << 6,
  // Revision 3.
  kCapFpga = 1 << 7,
};

// The link state a revision-2 HELLO_REPLY carries after the fastest baud.
enum LinkState : uint8_t { kLinkBusy = 1 << 0, kLinkOwnerWifi = 1 << 1, kLinkNeedsAuth = 1 << 2 };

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
constexpr size_t kNonceBytes = 16;       // AUTH challenge and answer nonces (revision 2)
constexpr size_t kTagBytes = 32;         // HMAC-SHA256 in AUTH and AUTH_OK
constexpr size_t kFrameTagBytes = 8;     // tag of each frame of a signed session
constexpr size_t kPairingKeyBytes = 32;
constexpr size_t kMaxSignedEncoded = kMaxEncoded + kFrameTagBytes;
constexpr size_t kMaxSignedWire = kMaxSignedEncoded + 1;

// FPGA_RUN's mode (revision 3): the board's timer, one cycle after another, or no generated clock at all.
enum FpgaMode : uint8_t { kFpgaTimer = 0, kFpgaFastest = 1, kFpgaFree = 2 };
// FPGA_STATUS_REPLY's state and autorun bytes.
enum FpgaState : uint8_t { kFpgaStateEmpty = 0, kFpgaStateStopped = 1, kFpgaStateRunning = 2 };
enum FpgaAutorun : uint8_t { kAutorunOff = 0, kAutorunThis = 1, kAutorunOther = 2 };
// The last problem the board met with its FPGA (docs/PROTOCOLO.md, the table of «FPGA en la placa»).
enum FpgaProblem : uint8_t {
  kProblemNone = 0, kProblemChunkOrder = 1, kProblemNoLoad = 2, kProblemIncomplete = 3, kProblemCrc = 4,
  kProblemCore = 5, kProblemFlashFull = 6, kProblemRamFull = 7, kProblemFlash = 8, kProblemNothingStored = 9,
  kProblemPinNotAllowed = 10, kProblemClockPort = 11, kProblemPinInUse = 12, kProblemWatchTooLong = 13,
  kProblemRunFailed = 14,
  // Revision 4 (firmware 0.6.0, the board's blocks): a run without a clock for a design with blocks (D-HW31); a
  // block's pin the board does not allow in its role, or one another port or block has (the block, the GPIO); a block's
  // driver that did not start (the block, the esp_err_t); a block's pin the bridge is using (the block, the GPIO).
  kProblemBlocksNeedClock = 15, kProblemBlockPin = 16, kProblemBlockStart = 17, kProblemBlockPinInUse = 18,
};
constexpr size_t kFpgaRunBody = 10;      // mode, clock port, millihertz, cycles
constexpr size_t kFpgaRunRecordBody = 11;  // revision 5: and «record» (1: record the run)
constexpr size_t kFpgaRecordReadBody = 8;  // revision 5: FPGA_RECORD_READ, the byte of the stream to read from (u64)
constexpr size_t kFpgaRecordHeader = 13;   // FPGA_RECORD_REPLY: state, cycles (u64), bytes still waiting (u32)
// FPGA_RECORD_REPLY's state: the values of kvfpga_record.h (KVFPGA_RECORDING...), and 0 when the run did not record.
enum FpgaRecordState : uint8_t { kRecordNone = 0, kRecordOn = 1, kRecordEnded = 2, kRecordFull = 3 };
constexpr size_t kFpgaStatusBody = 85;
constexpr size_t kFpgaChunkHeader = 4;   // the offset before a chunk's bytes
constexpr size_t kFpgaMaxChunk = kMaxBody - kFpgaChunkHeader;
constexpr uint8_t kFpgaNoClock = 0xFF;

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

// kBadTag: a frame of a signed session (revision 2) whose tag does not check.
enum DecodeResult { kDecoded, kBadCobs, kTooShort, kCrcMismatch, kTooLong, kBadTag };

// Decodes one block (without its 0x00).
DecodeResult frame_decode(const uint8_t* encoded, size_t len, Frame& f);

// The bytes before COBS (type, seq, body, crc) into raw (kMaxRaw bytes); returns their length.
size_t frame_raw(const Frame& f, uint8_t* raw);

// The frame in raw (type, seq, body, crc), checking its length and CRC.
DecodeResult frame_from_raw(const uint8_t* raw, size_t len, Frame& f);

// A body's numbers, little-endian as every number on the wire.
inline uint16_t get_u16(const uint8_t* p) { return uint16_t(p[0] | p[1] << 8); }
inline uint32_t get_u32(const uint8_t* p) { return uint32_t(p[0]) | uint32_t(p[1]) << 8 | uint32_t(p[2]) << 16 | uint32_t(p[3]) << 24; }
inline void put_u16(uint8_t* p, uint32_t v) {
  p[0] = uint8_t(v);
  p[1] = uint8_t(v >> 8);
}
inline void put_u32(uint8_t* p, uint32_t v) {
  put_u16(p, v);
  put_u16(p + 2, v >> 16);
}

}  // namespace kmila
