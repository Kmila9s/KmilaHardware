#!/usr/bin/env bash
# Link soak (HW-E2, docs/MEDICIONES.md): for each baud rate, flash the debug firmware built for it, then run the
# counter on the board timer at 10 kHz (the link saturated with WRITEs) and keep the run's summary, whose «enlace:»
# line has the board's good and bad-CRC frame counts. The board is left at the default 115200 afterwards.
#   tools/baud-soak.sh PORT SECONDS OUT.txt [BAUD…]     (run from the repo root, on the machine the board is plugged into)
set -euo pipefail
port=${1:?port, e.g. /dev/ttyUSB0}; seconds=${2:?seconds per rate}; out=${3:?output file}; shift 3
rates=("${@:-115200 460800 921600}")
[ $# -eq 0 ] && rates=(115200 460800 921600)
pio=${PIO:-pio}
board="dotnet host/kmila-board/bin/Release/net10.0/kmila-board.dll"
flash() {
  (cd firmware && PLATFORMIO_BUILD_FLAGS="-DKMILA_BAUD=$1" "$pio" run -e esp32dev_debug -t upload --upload-port "$port" >/dev/null) \
    || { echo "baud-soak: flashing the debug firmware at $1 baud failed on $port; run the pio command by hand to see why." >&2; exit 1; }
  sleep 3
}
: > "$out"
for b in "${rates[@]}"; do
  flash "$b"
  {
    echo "== $b baud, $(date -Is), load $(cut -d' ' -f1-3 /proc/loadavg)"
    $board hello --port "$port" --baud "$b" 2>&1 || true
    $board run --design designs/contador.vhdl --map maps/contador-esp32.json --port "$port" --baud "$b" \
      --clock timer:10000 --seconds "$seconds" 2>&1 | grep -E '^(fin|reloj|enlace|\[serial\])' || true
  } >> "$out"
done
flash 115200
echo "== done, board back at 115200" >> "$out"
