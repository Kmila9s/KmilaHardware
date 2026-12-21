#!/usr/bin/env bash
# HW-E5 (E5.5): the FPGA on the board on the bench's designs: each case with a netlist in conformance/kvfpga/bench and
# an input named like a clock, compiled without pins (its inputs stay at 0, as in tools/fpga-bench.sh), loaded and run
# as fast as the board goes (kmila-board fpga speed). One TSV line per case, to set beside tools/fpga-bench.sh's
# (docs/MEDICIONES.md). The board's speed does not depend on this machine's load: no idle wait.
# Usage: tools/fpga-board-bench.sh "<kmila-board command>" "<--port P | --board B>" <seconds> <out.tsv>
set -u
KB=${1:?kmila-board command, e.g. "dotnet host/kmila-board/bin/Release/net10.0/kmila-board.dll"}
WHERE=${2:?where the board is, e.g. "--port /dev/ttyUSB0"}
SECS=${3:-2}
OUT=${4:-fpga-board-bench.tsv}
HERE=$(cd "$(dirname "$0")/.." && pwd)
BENCH="$HERE/conformance/kvfpga/bench"

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
printf 'case\tkbit_bytes\tboard_cycles_per_s\tarena_bytes\theap_free\tstate\n' > "$OUT"
awk -F'\t' 'NR > 2 && $3 == "ok" { print $1 }' "$BENCH/index.tsv" |
while read -r c; do
  kbit="$WORK/$c.kbit"
  build=$($KB fpga build --netlist "$BENCH/$c.json.gz" --out "$kbit" 2>&1) || {
    printf '%s\t\t\t\t\tERROR %s\n' "$c" "$(head -1 <<<"$build" | tr '\t' ' ')" >> "$OUT"; continue; }
  # A design without an input named like a clock has no cycles to measure: the PC says so before it runs.
  probe=$($KB fpga sim --kbit "$kbit" --cycles 1 --every 0 2>&1 >/dev/null)
  case "$probe" in
    *"named like a clock"*) echo "fpga-board-bench: $c: no input named like a clock, left out" >&2; continue ;;
  esac
  bytes=$(wc -c < "$kbit" | tr -d ' ')
  # shellcheck disable=SC2086  # WHERE is two words on purpose
  load=$($KB fpga load --kbit "$kbit" $WHERE 2>&1) || {
    printf '%s\t%s\t\t\t\tERROR %s\n' "$c" "$bytes" "$(tail -1 <<<"$load" | tr '\t' ' ')" >> "$OUT"; continue; }
  # shellcheck disable=SC2086
  speed=$($KB fpga speed --kbit "$kbit" --seconds "$SECS" $WHERE 2>&1) || {
    printf '%s\t%s\t\t\t\tERROR %s\n' "$c" "$bytes" "$(tail -1 <<<"$speed" | tr '\t' ' ')" >> "$OUT"; continue; }
  line=$(grep "ciclos/s" <<<"$speed" | tail -1)
  per_s=$(sed -E 's/^([0-9]+) ciclos\/s.*/\1/' <<<"$line")
  arena=$(sed -E 's/.*arena de ([0-9]+) bytes.*/\1/' <<<"$line")
  free=$(sed -E 's/.*, ([0-9]+) bytes libres.*/\1/' <<<"$line")
  printf '%s\t%s\t%s\t%s\t%s\tok\n' "$c" "$bytes" "$per_s" "$arena" "$free" >> "$OUT"
done
# shellcheck disable=SC2086
$KB fpga erase $WHERE > /dev/null 2>&1 || echo "fpga-board-bench: the board's FPGA could not be erased at the end: run kmila-board fpga erase $WHERE" >&2
echo "$(($(wc -l < "$OUT") - 1)) cases -> $OUT"
