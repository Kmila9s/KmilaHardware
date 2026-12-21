#!/usr/bin/env bash
# HW-E4 (E4.6): the virtual FPGA's native core next to Kmila's interpreter (HW0) on the same designs: every bench case
# with a netlist in conformance/kvfpga/bench and an input named like a clock. One TSV line per case (docs/MEDICIONES.md).
# Usage: tools/fpga-bench.sh "<kmila-board command>" <seconds> <cycles> <out.tsv>
#   seconds: the interpreter's run per design (kmila-board bench); cycles: the native core's (kmila-board fpga sim).
# The cases come from the sibling read-only clone (../SimulatorBench/Cases). MAX_LOAD and IDLE_WAIT as in tools/idle.sh.
set -u
KB=${1:?kmila-board command, e.g. "dotnet host/kmila-board/bin/Release/net10.0/kmila-board.dll"}
SECS=${2:-2}
CYCLES=${3:-1000000}
OUT=${4:-fpga-bench.tsv}
HERE=$(cd "$(dirname "$0")/.." && pwd)
CASES="${CASES:-$HERE/../SimulatorBench/Cases}"
BENCH="$HERE/conformance/kvfpga/bench"
# shellcheck source=tools/idle.sh
. "$HERE/tools/idle.sh"
[ -d "$CASES" ] || { echo "fpga-bench: no bench cases at $CASES (set CASES)." >&2; exit 2; }

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
printf 'case\tentity\tclock\tinterpreter_hz\tcore_cycles_per_s\tcore_over_interpreter\tload1\tstate\n' > "$OUT"
awk -F'\t' 'NR > 2 && $3 == "ok" { print $1 }' "$BENCH/index.tsv" |
while read -r c; do
  variant="$CASES/$c/variants/vhdl"
  # One read of the variant: the entity on the first line, then its sources (a loop, not mapfile: macOS has bash 3).
  entity="" designs=()
  while read -r line; do
    if [ -z "$entity" ]; then entity=$line; else designs+=(--design "$variant/reference/$line"); fi
  done < <(python3 -c 'import json,sys; v=json.load(open(sys.argv[1])); print(v["entity"]); print("\n".join(v["sources"]))' "$variant/variant.json")
  # Compiled once; a design without an input named like a clock (combinational, or a clock under another name) has
  # no cycles to compare, and kmila-board says so before running, so this needs no idle machine.
  kbit="$WORK/$c.kbit"
  build=$($KB fpga build --netlist "$BENCH/$c.json.gz" --out "$kbit" 2>&1) || {
    printf '%s\t%s\tERROR\t%s\t\t\t-\t-\n' "$c" "$entity" "$(head -1 <<<"$build" | tr '\t' ' ')" >> "$OUT"; continue; }
  probe=$($KB fpga sim --kbit "$kbit" --cycles 1 --every 0 2>&1 >/dev/null)
  case "$probe" in
    *"named like a clock"*) echo "fpga-bench: $c: no input named like a clock, left out" >&2; continue ;;
    *"cycles/s"*) ;;
    *) printf '%s\t%s\tERROR\t%s\t\t\t-\t-\n' "$c" "$entity" "$(head -1 <<<"$probe" | tr '\t' ' ')" >> "$OUT"; continue ;;
  esac
  state=$(wait_idle)
  load=$(load1)
  core=$($KB fpga sim --kbit "$kbit" --cycles "$CYCLES" --every 0 2>&1 >/dev/null | grep "cycles/s" | tail -1)
  clock=$(sed -E 's/^[0-9]+ cycles of ([^ ]+) .*/\1/' <<<"$core")
  per_s=$(sed -E 's/.*: ([0-9]+) cycles\/s.*/\1/' <<<"$core")
  run=$($KB bench "${designs[@]}" --entity "$entity" --seconds "$SECS" 2>&1)
  engine=$(grep " Hz" <<<"$run" | tail -1)
  if [ -z "$engine" ]; then
    printf '%s\t%s\t%s\tERROR %s\t%s\t\t%s\t%s\n' "$c" "$entity" "$clock" "$(head -1 <<<"$run" | tr '\t' ' ')" "$per_s" "$load" "$state" >> "$OUT"
    continue
  fi
  hz=$(awk -F'\t' '{ for (i = 1; i <= NF; i++) if ($i ~ / Hz$/) { sub(/ Hz$/, "", $i); print $i } }' <<<"$engine")
  ratio=$(awk -v a="$per_s" -v b="$hz" 'BEGIN { if (b > 0) printf "%.0f", a / b; else print "-" }')
  printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$c" "$entity" "$clock" "$hz" "$per_s" "$ratio" "$load" "$state" >> "$OUT"
done
echo "$(($(wc -l < "$OUT") - 1)) cases -> $OUT"
