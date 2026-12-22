#!/usr/bin/env python3
"""Generates conformance/frames.txt: the reference vectors of the Kmila board protocol (docs/PROTOCOLO.md).

The firmware (C++) and the host (.NET) are each tested against the file this writes; this script is only the
tool that writes it, kept so the vectors can be regenerated and reviewed. Run: python3 -I conformance/gen_frames.py
"""
import hashlib
import hmac
from pathlib import Path


def crc16_ccitt_false(data: bytes) -> int:
    crc = 0xFFFF
    for b in data:
        crc ^= b << 8
        for _ in range(8):
            crc = ((crc << 1) ^ 0x1021) if crc & 0x8000 else (crc << 1)
            crc &= 0xFFFF
    return crc


def cobs_encode(data: bytes) -> bytes:
    out = bytearray([0])
    code_at, code = 0, 1
    for b in data:
        if b == 0:
            out[code_at] = code
            code_at, code = len(out), 1
            out.append(0)
        else:
            out.append(b)
            code += 1
            if code == 0xFF:
                out[code_at] = code
                code_at, code = len(out), 1
                out.append(0)
    out[code_at] = code
    return bytes(out)


def frame(payload: bytes) -> bytes:
    crc = crc16_ccitt_false(payload)
    return cobs_encode(payload + bytes([crc & 0xFF, crc >> 8])) + b"\x00"


assert crc16_ccitt_false(b"123456789") == 0x29B1  # the published check value of CRC-16/CCITT-FALSE

CASES = [
    ("hello_v0", bytes([0x01, 0x00, 0x00])),
    ("config_gpio2_output_low", bytes([0x02, 0x01, 2, 3, 0])),
    ("config_gpio0_input_pullup", bytes([0x02, 0x02, 0, 1, 0])),
    ("write_two_pins", bytes([0x03, 0x03, 2, 4, 1, 5, 0])),
    ("write_zero_pins", bytes([0x03, 0x04, 0])),
    ("reset", bytes([0x04, 0x05])),
    ("ping_seq_255", bytes([0x05, 0xFF])),
    ("hello_reply_debug_esp32", bytes([0x81, 0x00, 0, 0, 1, 0, 1, 13]) + b"esp32-devkitc"),
    ("ack_ok", bytes([0x82, 0x00, 0x01, 0])),
    ("ack_pin_not_allowed", bytes([0x82, 0x01, 0x02, 4])),
    ("input_gpio0_low_t1000000", bytes([0x83, 0x02, 0, 0]) + (1_000_000).to_bytes(4, "little")),
    ("input_t_max", bytes([0x83, 0x03, 4, 1]) + (0xFFFFFFFF).to_bytes(4, "little")),
    ("log_info_hola", bytes([0x84, 0x04, 1, 4]) + b"hola"),
    ("stats", bytes([0x85, 0x05]) + (10).to_bytes(4, "little") + (0).to_bytes(4, "little")
     + (7).to_bytes(4, "little") + (3).to_bytes(4, "little")),
    ("pong", bytes([0x86, 0x06])),
    ("all_zero_body", bytes([0x03, 0x00, 3, 0, 0, 0, 0, 0, 0])),
    ("max_frame_254_bytes", bytes([0x84, 0x07, 2, 248]) + bytes((i % 250) + 1 for i in range(248))),
]


def u32(n: int) -> bytes:
    return n.to_bytes(4, "little")


# Revision 1 (2026-12-13, HW-E2): board clock, cycle-stamped inputs, 7-segment displays, capabilities in the hello.
# Additive: the revision-0 vectors above never change; these are appended after them.
CASES += [
    ("hello_reply_rev1_caps_debug_esp32", bytes([0x81, 0x00, 0, 0, 2, 0, 1, 13]) + b"esp32-devkitc"
     + bytes([0x0F]) + u32(10) + u32(10_000_000) + bytes([2, 8])),
    ("input_rev1_cycle41_bounces6", bytes([0x83, 0x08, 0, 0]) + u32(2_000_000) + u32(41) + bytes([6])),
    ("clock_start_timer_50hz_echo_gpio2", bytes([0x06, 0x09, 0]) + u32(50_000) + bytes([0xFF, 0, 0]) + u32(0)
     + u32(5) + bytes([2])),
    ("clock_start_pin_gpio0_falling_pullup_20ms", bytes([0x06, 0x0A, 1]) + u32(0) + bytes([0, 1, 1]) + u32(20_000)
     + u32(1) + bytes([0xFF])),
    ("clock_done_250", bytes([0x07, 0x0B]) + u32(250)),
    ("clock_stop", bytes([0x08, 0x0C])),
    ("clock_report", bytes([0x87, 0x0D]) + u32(250) + u32(5_000_000) + u32(3) + u32(41_000) + u32(0) + u32(10_000)),
    ("display_config_4_digits_common_anode", bytes([0x09, 0x0E, 0, 4, 0x07]) + (100).to_bytes(2, "little")
     + bytes([18, 19, 21, 22, 23, 25, 26, 0xFF]) + bytes([27, 32, 33, 14])),
    ("display_digits_1234", bytes([0x0A, 0x0F, 0, 0, 4, 0x06, 0x5B, 0x4F, 0x66])),
    ("display_feed_two_states", bytes([0x0B, 0x10, 0, 2, 0x3F, 0x01, 0x06, 0x02])),
    ("display_trace_one_round", bytes([0x88, 0x11, 0]) + u32(1_000) + u32(2_500) + bytes([4, 0x0E, 0xF9, 0x0D, 0xA4, 0x0B, 0xB0, 0x07, 0x99])),
    ("ack_pin_in_use", bytes([0x82, 0x12, 0x0A, 8])),
    ("ack_no_session", bytes([0x82, 0x13, 0x05, 12])),
]


# Revision 2 (2026-12-14, HW-E3): Wi-Fi (TCP with the same frames), pairing and per-frame tags, the board's own access
# point, negotiated USB baud. Additive again: appended after revision 1. The SSIDs and passwords here are made up.
AUTH_KEY = bytes(range(32))                      # a pairing key (32 bytes)
NONCE_B = bytes(range(0xA0, 0xB0))               # the board's nonce (16 bytes)
NONCE_H = bytes(range(0xC0, 0xD0))               # the host's nonce (16 bytes)


def hmac256(key: bytes, data: bytes) -> bytes:
    return hmac.new(key, data, hashlib.sha256).digest()


TAG_H = hmac256(AUTH_KEY, b"kmila-auth-h" + NONCE_B + NONCE_H)
TAG_B = hmac256(AUTH_KEY, b"kmila-auth-b" + NONCE_H + NONCE_B)
SESSION_KEY = hmac256(AUTH_KEY, b"kmila-session" + NONCE_B + NONCE_H)


def raw_frame(payload: bytes) -> bytes:
    crc = crc16_ccitt_false(payload)
    return payload + bytes([crc & 0xFF, crc >> 8])


def frame_tag(session_key: bytes, direction: bytes, n: int, raw: bytes) -> bytes:
    return hmac256(session_key, direction + n.to_bytes(4, "little") + raw)[:8]


def lstr(text: bytes) -> bytes:
    return bytes([len(text)]) + text


CAPS_REV2 = bytes([0x7F]) + u32(10) + u32(10_000_000) + bytes([2, 8])   # bits 0-6: clock, displays, trace, Wi-Fi, AP, baud
CASES += [
    ("hello_reply_rev2_usb", bytes([0x81, 0x00, 0, 0, 3, 0, 1, 13]) + b"esp32-devkitc" + CAPS_REV2 + u32(921_600) + bytes([0x00])),
    ("hello_reply_rev2_tcp_with_nonce", bytes([0x81, 0x00, 0, 0, 3, 0, 0, 13]) + b"esp32-devkitc" + CAPS_REV2 + u32(921_600)
     + bytes([0x04]) + NONCE_B),
    ("hello_reply_rev2_busy_over_wifi", bytes([0x81, 0x00, 0, 0, 3, 0, 1, 13]) + b"esp32-devkitc" + CAPS_REV2 + u32(921_600) + bytes([0x03])),
    ("wifi_scan", bytes([0x0C, 0x14])),
    ("wifi_scan_reply_two_networks", bytes([0x89, 0x14, 5, 2]) + bytes([0xC4, 6, 7]) + lstr(b"aula-2.4")
     + bytes([0xB5, 11, 3]) + lstr(b"lab")),
    ("wifi_config_station", bytes([0x0D, 0x15, 1, 0x01]) + lstr(b"aula-2.4") + lstr(b"contrasena-12") + lstr(b"") + lstr(b"")),
    ("wifi_config_own_network_named", bytes([0x0D, 0x16, 2, 0x06]) + lstr(b"") + lstr(b"") + lstr(b"clave-de-la-placa") + lstr(b"lab1")),
    ("wifi_status", bytes([0x0E, 0x17])),
    ("wifi_status_reply_connected", bytes([0x8A, 0x17, 1, 2, 0, 0, 0xC4, 6, 192, 168, 0, 57]) + (7269).to_bytes(2, "little")
     + bytes([0]) + lstr(b"aula-2.4") + lstr(b"kmila-a1b2c3") + bytes([2]) + lstr(b"mac") + lstr(b"homelab")),
    ("wifi_forget", bytes([0x0F, 0x18])),
    ("pair_mac", bytes([0x10, 0x19]) + lstr(b"mac") + AUTH_KEY),
    ("unpair_all", bytes([0x11, 0x1A, 0])),
    ("auth", bytes([0x12, 0x1B]) + NONCE_H + TAG_H),
    ("auth_ok", bytes([0x8B, 0x1B]) + TAG_B),
    ("set_baud_921600", bytes([0x13, 0x1C]) + u32(921_600)),
    ("wifi_drop_3000ms", bytes([0x14, 0x1D]) + u32(3_000)),
    ("stats_rev2", bytes([0x85, 0x1E]) + u32(10) + u32(0) + u32(7) + u32(3) + u32(1) + u32(2)),
    ("ack_busy", bytes([0x82, 0x1F, 0x01, 13])),
    ("ack_auth_required", bytes([0x82, 0x20, 0x02, 14])),
    ("ack_auth_failed", bytes([0x82, 0x21, 0x1B, 15])),
    ("ack_usb_only", bytes([0x82, 0x22, 0x10, 16])),
    ("ack_wifi_bad_config", bytes([0x82, 0x23, 0x0D, 17])),
    ("ack_pairing_full", bytes([0x82, 0x24, 0x19, 18])),
    ("bye", bytes([0x15, 0x25])),
]


def u16(n: int) -> bytes:
    return n.to_bytes(2, "little")


def u64(n: int) -> bytes:
    return n.to_bytes(8, "little")


def fpga_run(mode: int, clock_port: int, milli_hz: int, cycles: int) -> bytes:
    return bytes([mode, clock_port]) + u32(milli_hz) + u32(cycles)


def core_error(code: int, kind: int, index: int, field: int, op: int, expected: int, got: int) -> bytes:
    return b"".join(u32(v) for v in (code, kind, index, field, op, expected, got))


def fpga_status(state, size, crc, cycles, run, autorun, ports, watches, arena, heap_free, heap_block, space,
                problem=0, expected=0, got=0, core=core_error(0, 0, 0, 0, 0, 0, 0)) -> bytes:
    return (bytes([state]) + u32(size) + u32(crc) + u64(cycles) + run + bytes([autorun]) + u16(ports) + u16(watches)
            + u32(arena) + u32(heap_free) + u32(heap_block) + u32(space) + bytes([problem]) + u32(expected) + u32(got) + core)


# Revision 3 (2026-12-21, HW-E5): the virtual FPGA on the board (load in chunks, run, status, autorun, erase, watches).
# Additive: appended after revision 2. Capabilities bit 7 = FPGA on the board.
CAPS_REV3 = bytes([0xFF]) + u32(10) + u32(10_000_000) + bytes([2, 8])
RUN_TIMER_2HZ = fpga_run(0, 0, 2_000, 0)
CASES += [
    ("hello_reply_rev3_usb", bytes([0x81, 0x00, 0, 0, 5, 0, 1, 13]) + b"esp32-devkitc" + CAPS_REV3 + u32(921_600) + bytes([0x00])),
    ("fpga_load_begin", bytes([0x16, 0x26]) + u32(1_234) + u32(0xDEADBEEF)),
    ("fpga_load_first_chunk", bytes([0x17, 0x27]) + u32(0) + b"KBIT" + bytes([1, 0, 0, 0])),
    ("fpga_load_chunk_at_240", bytes([0x17, 0x28]) + u32(240) + bytes(range(1, 247))),
    ("fpga_load_end", bytes([0x18, 0x29])),
    ("fpga_run_timer_2hz_port0", bytes([0x19, 0x2A]) + RUN_TIMER_2HZ),
    ("fpga_run_fastest_10000_cycles", bytes([0x19, 0x2B]) + fpga_run(1, 0, 0, 10_000)),
    ("fpga_run_free", bytes([0x19, 0x2C]) + fpga_run(2, 0xFF, 0, 0)),
    ("fpga_stop", bytes([0x1A, 0x2D])),
    ("fpga_status", bytes([0x1B, 0x2E])),
    ("fpga_status_reply_running", bytes([0x8C, 0x2E]) + fpga_status(2, 1_234, 0xDEADBEEF, 5_000_000_123, RUN_TIMER_2HZ, 1,
                                                                    3, 1, 512, 180_000, 110_000, 1_400_000)),
    ("fpga_status_reply_crc_problem", bytes([0x8C, 0x2F]) + fpga_status(0, 0, 0, 0, fpga_run(0, 0, 0, 0), 0, 0, 0, 0,
                                                                         180_000, 110_000, 1_400_000, 4, 0xDEADBEEF, 0x12345678)),
    ("fpga_status_reply_oscillation", bytes([0x8C, 0x30]) + fpga_status(1, 1_234, 0xDEADBEEF, 41, fpga_run(1, 0, 0, 0), 2,
                                                                         3, 1, 512, 180_000, 110_000, 1_400_000, 14, 0, 0,
                                                                         core_error(18, 2, 7, 0, 0, 256, 0))),
    ("fpga_autorun_on_timer_2hz", bytes([0x1C, 0x31, 1]) + RUN_TIMER_2HZ),
    ("fpga_autorun_off", bytes([0x1C, 0x32, 0])),
    ("fpga_erase", bytes([0x1D, 0x33])),
    ("fpga_watch_two_signals", bytes([0x1E, 0x34, 2]) + u16(0) + u16(3)),
    ("fpga_watch_reply", bytes([0x8D, 0x34]) + u64(41) + bytes([2]) + u16(0) + bytes([1]) + u32(1)
     + u16(3) + bytes([2]) + u32(0x89ABCDEF) + u32(0x1)),
    ("ack_fpga_running", bytes([0x82, 0x35, 0x02, 19])),
    ("ack_bitstream_bad", bytes([0x82, 0x36, 0x18, 20])),
    ("ack_bitstream_too_big", bytes([0x82, 0x37, 0x16, 21])),
    ("ack_fpga_empty", bytes([0x82, 0x38, 0x19, 22])),
    ("ack_fpga_storage", bytes([0x82, 0x39, 0x18, 23])),
    # Revision 5 (firmware 0.7.0, HW-E7): a run recorded and its stream read (docs/GRABACION.md).
    ("fpga_run_recorded_timer_2hz", bytes([0x19, 0x3A]) + RUN_TIMER_2HZ + bytes([1])),
    ("fpga_record_read", bytes([0x1F, 0x3B]) + u64(0)),
    ("fpga_record_read_from_237", bytes([0x1F, 0x3E]) + u64(237)),
    ("fpga_record_reply_first_record", bytes([0x8E, 0x3B, 1]) + u64(0) + u32(0)
     + bytes([1]) + b"KREC" + bytes([1]) + u32(0xDEADBEEF) + bytes([1, 0x80, 0x08, 13]) + RUN_TIMER_2HZ + bytes([0, 7, 0])),
    ("fpga_record_reply_none", bytes([0x8E, 0x3C, 0]) + u64(0) + u32(0)),
    ("fpga_record_reply_full", bytes([0x8E, 0x3D, 3]) + u64(123_456) + u32(0) + bytes([11, 0xC0, 0xC4, 0x07])),
]

# The tags of a signed session (conformance/auth.txt): the handshake, then frames each way with their tag and the wire
# bytes a TCP link carries after AUTH_OK: COBS(type seq body crc tag8) 0x00.
TAGGED = [
    ("host_ping_n0", b"H", 0, bytes([0x05, 0x01])),
    ("host_write_n1", b"H", 1, bytes([0x03, 0x02, 2, 2, 1, 4, 0])),
    ("board_pong_n0", b"B", 0, bytes([0x86, 0x01])),
    ("board_clock_n7", b"B", 7, bytes([0x87, 0x09]) + u32(250) + u32(5_000_000) + u32(3) + u32(41_000) + u32(0) + u32(10_000)),
    ("host_ping_n4294967295", b"H", 0xFFFFFFFF, bytes([0x05, 0xFF])),
]
auth_lines = [
    "# Kmila board protocol, revision 2 — signed sessions over TCP (docs/PROTOCOLO.md, «Seguridad»). Written by gen_frames.py; do not edit.",
    "# handshake | name | key | nonce_b | nonce_h | tag_h = HMAC(key, 'kmila-auth-h'|nonce_b|nonce_h) | tag_b = HMAC(key, 'kmila-auth-b'|nonce_h|nonce_b) | session key = HMAC(key, 'kmila-session'|nonce_b|nonce_h)",
    "# tag | name | session key | direction (H host->board, B board->host) | n | raw (type seq body crc) | tag8 = HMAC(session key, dir|n u32 le|raw)[0:8] | wire = COBS(raw|tag8) 00",
    f"handshake | session_a | {AUTH_KEY.hex()} | {NONCE_B.hex()} | {NONCE_H.hex()} | {TAG_H.hex()} | {TAG_B.hex()} | {SESSION_KEY.hex()}",
]
for name, direction, n, payload in TAGGED:
    raw = raw_frame(payload)
    tag = frame_tag(SESSION_KEY, direction, n, raw)
    auth_lines.append(f"tag | {name} | {SESSION_KEY.hex()} | {direction.decode()} | {n} | {raw.hex()} | {tag.hex()} | {(cobs_encode(raw + tag) + b'\x00').hex()}")
Path(__file__).with_name("auth.txt").write_text("\n".join(auth_lines) + "\n", encoding="utf-8")


def c_bytes(data: bytes) -> str:
    return "{" + ", ".join(f"0x{b:02x}" for b in data) + "}"


# The same signed session as a C header: the firmware's tests run on the board too, where there is no file to read.
header = [
    "// Kmila board protocol, revision 2 — the signed session of conformance/auth.txt as C arrays, for the firmware's",
    "// tests (natively and on the board). Written by gen_frames.py; do not edit.",
    "#pragma once",
    "#include <stddef.h>",
    "#include <stdint.h>",
    "",
    "namespace kmila_vectors {",
    "",
    f"static const uint8_t kKey[32] = {c_bytes(AUTH_KEY)};",
    f"static const uint8_t kNonceB[16] = {c_bytes(NONCE_B)};",
    f"static const uint8_t kNonceH[16] = {c_bytes(NONCE_H)};",
    f"static const uint8_t kTagH[32] = {c_bytes(TAG_H)};",
    f"static const uint8_t kTagB[32] = {c_bytes(TAG_B)};",
    f"static const uint8_t kSessionKey[32] = {c_bytes(SESSION_KEY)};",
    "",
    "struct TaggedVector {",
    "  const char* name;",
    "  uint8_t dir;",
    "  uint32_t n;",
    "  const uint8_t* raw;",
    "  size_t raw_len;",
    "  uint8_t tag[8];",
    "  const uint8_t* wire;",
    "  size_t wire_len;",
    "};",
    "",
]
entries = []
for i, (name, direction, n, payload) in enumerate(TAGGED):
    raw = raw_frame(payload)
    tag = frame_tag(SESSION_KEY, direction, n, raw)
    wire = cobs_encode(raw + tag) + b"\x00"
    header.append(f"static const uint8_t kRaw{i}[] = {c_bytes(raw)};")
    header.append(f"static const uint8_t kWire{i}[] = {c_bytes(wire)};")
    entries.append(f'    {{"{name}", \'{direction.decode()}\', {n}u, kRaw{i}, sizeof kRaw{i}, {c_bytes(tag)}, kWire{i}, sizeof kWire{i}}},')
header += ["", "static const TaggedVector kTagged[] = {"] + entries + ["};", "", "}  // namespace kmila_vectors", ""]
Path(__file__).with_name("auth_vectors.h").write_text("\n".join(header), encoding="utf-8")

lines = [
    "# Kmila board protocol v0 (revisions 0 to 5) — conformance vectors (docs/PROTOCOLO.md). Written by gen_frames.py; do not edit.",
    "# name | payload (type seq body) hex | crc16 ccitt-false hex | cobs frame hex (with the trailing 00)",
]
for name, payload in CASES:
    lines.append(f"{name} | {payload.hex()} | {crc16_ccitt_false(payload):04x} | {frame(payload).hex()}")
Path(__file__).with_name("frames.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")
print(f"{len(CASES)} vectors and {len(TAGGED) + 1} signed-session vectors written")
