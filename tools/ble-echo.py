#!/usr/bin/env python3
"""The BLE side of the board's ble_echo test (HW-E6, Esp32BlocksHardwareTests): finds the peripheral by NAME, connects,
writes N packets to the Nordic UART Service's RX and waits for each one back as a TX notification.

  ble-echo.py NAME [COUNT] [SCAN_SECONDS]

Prints one line: "ble echo: OK/COUNT exact, rtt median M ms, p95 P ms, mtu U" and exits 0 when all came back;
otherwise says what failed (not found, no connection, a packet lost or changed) and exits 1. Needs bleak
(~/kmila-hw/venv on the homelab's Pi 5) and a Bluetooth adapter."""
import asyncio
import sys
import time

from bleak import BleakClient, BleakScanner

NUS_RX = "6e400002-b5a3-f393-e0a9-e50e24dcca9e"
NUS_TX = "6e400003-b5a3-f393-e0a9-e50e24dcca9e"


async def main(name: str, count: int, scan_seconds: float) -> int:
    device = await BleakScanner.find_device_by_name(name, timeout=scan_seconds)
    if device is None:
        print(f"ble echo: no peripheral named {name!r} advertised within {scan_seconds:.0f} s "
              "(is the design running on the board, with its kmila_ble block?)")
        return 1
    replies: asyncio.Queue = asyncio.Queue()
    async with BleakClient(device) as client:
        await client.start_notify(NUS_TX, lambda _, data: replies.put_nowait(bytes(data)))
        rtts, exact, problems = [], 0, []
        for i in range(count):
            packet = f"kmila ble {i:03d} ".encode() * 2
            start = time.monotonic()
            await client.write_gatt_char(NUS_RX, packet, response=True)
            try:
                back = await asyncio.wait_for(replies.get(), timeout=2.0)
            except asyncio.TimeoutError:
                problems.append(f"packet {i} did not come back within 2 s")
                continue
            rtts.append((time.monotonic() - start) * 1000)
            if back == packet:
                exact += 1
            else:
                problems.append(f"packet {i}: sent {packet!r}, got {back!r}")
        mtu = client.mtu_size
    rtts.sort()
    median = rtts[len(rtts) // 2] if rtts else float("nan")
    p95 = rtts[int(len(rtts) * 0.95)] if rtts else float("nan")
    print(f"ble echo: {exact}/{count} exact, rtt median {median:.1f} ms, p95 {p95:.1f} ms, mtu {mtu}")
    for p in problems[:5]:
        print("  " + p)
    return 0 if exact == count else 1


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print(__doc__)
        sys.exit(2)
    sys.exit(asyncio.run(main(sys.argv[1], int(sys.argv[2]) if len(sys.argv) > 2 else 50,
                              float(sys.argv[3]) if len(sys.argv) > 3 else 15.0)))
