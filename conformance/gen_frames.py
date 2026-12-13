#!/usr/bin/env python3
"""Generates conformance/frames.txt: the reference vectors of the Kmila board protocol (docs/PROTOCOLO.md).

The firmware (C++) and the host (.NET) are each tested against the file this writes; this script is only the
tool that writes it, kept so the vectors can be regenerated and reviewed. Run: python3 -I conformance/gen_frames.py
"""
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

lines = [
    "# Kmila board protocol v0 (revisions 0 and 1) — conformance vectors (docs/PROTOCOLO.md). Written by gen_frames.py; do not edit.",
    "# name | payload (type seq body) hex | crc16 ccitt-false hex | cobs frame hex (with the trailing 00)",
]
for name, payload in CASES:
    lines.append(f"{name} | {payload.hex()} | {crc16_ccitt_false(payload):04x} | {frame(payload).hex()}")
Path(__file__).with_name("frames.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")
print(f"{len(CASES)} vectors written")
