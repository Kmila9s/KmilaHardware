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

lines = [
    "# Kmila board protocol v0 — conformance vectors (docs/PROTOCOLO.md). Written by gen_frames.py; do not edit.",
    "# name | payload (type seq body) hex | crc16 ccitt-false hex | cobs frame hex (with the trailing 00)",
]
for name, payload in CASES:
    lines.append(f"{name} | {payload.hex()} | {crc16_ccitt_false(payload):04x} | {frame(payload).hex()}")
Path(__file__).with_name("frames.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")
print(f"{len(CASES)} vectors written")
