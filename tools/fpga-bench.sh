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
# shellcheck source=tools/fpga-cases.sh
. "$HERE/tools/fpga-cases.sh"
[ -d "$CASES" ] || { echo "fpga-bench: no bench cases at $CASES (set CASES)." >&2; exit 2; }

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
printf 'case\tentity\tclock\tinterpreter_hz\tcore_cycles_per_s\tcore_over_interpreter\tload1\tstate\n' > "$OUT"
fpga_cases |
while read -r c; do
  variant="$CASES/$c/variants/vhdl"
  # One read of the variant: the entity on the first line, then its sources (a loop, not mapfile: macOS has bash 3).
  entity="" designs=()
  while read -r line; do
    if [ -z "$entity" ]; then entity=$line; else designs+=(--design "$variant/reference/$line"); fi
  done < <(python3 -c 'import json,sys; v=json.load(open(sys.argv[1])); print(v["entity"]); print("\n".join(v["sources"]))' "$variant/variant.json")
  # Compiled once, before waiting for an idle machine (which only the measurements need).
  kbit="$WORK/$c.kbit"
  err=$(fpga_case_kbit "$c" "$kbit")
  case $? in
    2) continue ;;
    1) printf '%s\t%s\tERROR\t%s\t\t\t-\t-\n' "$c" "$entity" "$err" >> "$OUT"; continue ;;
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
