#!/usr/bin/env bash
# Wi-Fi soak (HW-E3, docs/MEDICIONES.md): for each rate, the counter on the board timer over Wi-Fi, keeping the run's
# summary («reloj:» with the effective Hz and the waits, «enlace:» with the frames the board took, the bad tags and the
# Wi-Fi reconnections). The link-side twin of tools/baud-soak.sh; nothing is flashed.
#   tools/wifi-soak.sh BOARD SECONDS OUT.txt [HZ…]     (run from the repo root; BOARD = kmila-xxxxxx or tcp:IP)
# The PC's pairing key comes from this system's secret store. Where there is none (a Linux server), set KEY_STDIN=1
# and pipe the key in: it is read once and handed to each run on its standard input, never as an argument or a file.
set -euo pipefail
target=${1:?board, e.g. kmila-a1b2c3 or tcp:192.168.0.48}; seconds=${2:?seconds per rate}; out=${3:?output file}; shift 3
rates=("$@"); [ $# -eq 0 ] && rates=(50 2000 10000)
board=${KMILA_BOARD_CLI:-dotnet host/kmila-board/bin/Release/net10.0/kmila-board.dll}
key=""
if [ "${KEY_STDIN:-0}" = 1 ]; then
  IFS= read -r key || true
  [ -n "$key" ] || { echo "wifi-soak: KEY_STDIN=1 but nothing came on standard input; pipe the pairing key in." >&2; exit 1; }
fi
cli() {  # the CLI with the key on its standard input when there is one
  if [ -n "$key" ]; then printf '%s\n' "$key" | $board "$@" --key-stdin; else $board "$@"; fi
}
: > "$out"
for hz in "${rates[@]}"; do
  {
    echo "== $hz Hz over Wi-Fi to $target, $(date +%Y-%m-%dT%H:%M:%S%z) on $(uname -sm)$([ -r /proc/loadavg ] && echo ", load $(cut -d' ' -f1-3 /proc/loadavg)")"
    cli hello --board "$target" 2>&1 || true
    cli run --design designs/contador.vhdl --map maps/contador-esp32.json --board "$target" \
      --clock "timer:$hz" --seconds "$seconds" 2>&1 | grep -E '^(fin|reloj|enlace|salidas|kmila-board:)' || true
  } >> "$out"
done
echo "== done" >> "$out"
