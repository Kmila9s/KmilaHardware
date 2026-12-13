#!/usr/bin/env bash
# HW0: real-time ceiling of M-Puente. Runs `kmila-board bench` on every practice solution and every CLI design and
# writes one TSV line per design (docs/MEDICIONES.md). Usage: tools/bench-all.sh <kmila-board command> <seconds> <out.tsv>
# The designs come from the sibling read-only clone (../App/Kmila) and, when present, ../../Tests/baseline/cli-designs.
#
# MAX_LOAD (optional, Linux): before each design, wait until the 1-minute load average is below MAX_LOAD, so the number
# is not the floor of a busy machine. The bench itself keeps one core busy (it adds about 1 to the load), so a value
# around 1.5 means "nothing else running". IDLE_WAIT (seconds, default 1800) bounds each wait; a design measured after
# the wait ran out is marked "busy" in the TSV instead of being passed off as an idle measurement.
set -u
KB=${1:?kmila-board command, e.g. "dotnet host/kmila-board/bin/Release/net10.0/kmila-board.dll"}
SECS=${2:-2}
OUT=${3:-bench.tsv}
MAX_LOAD=${MAX_LOAD:-}
IDLE_WAIT=${IDLE_WAIT:-1800}
HERE=$(cd "$(dirname "$0")/.." && pwd)
PRACTICE="$HERE/../App/Kmila/Kmila.Shared/wwwroot/Practice"
CLI_DESIGNS="${CLI_DESIGNS:-$HERE/../../Tests/baseline/cli-designs}"

load1() { cut -d' ' -f1 /proc/loadavg 2>/dev/null || echo "-"; }

# Prints "idle" once the load is below MAX_LOAD, or "busy" when IDLE_WAIT ran out first.
wait_idle() {
  [ -z "$MAX_LOAD" ] && { echo "-"; return; }
  if [ ! -r /proc/loadavg ]; then
    echo "bench-all: MAX_LOAD needs /proc/loadavg (Linux); measuring without waiting." >&2
    echo "-"; return
  fi
  local waited=0
  while awk -v l="$(load1)" -v m="$MAX_LOAD" 'BEGIN { exit !(l >= m) }'; do
    if [ "$waited" -ge "$IDLE_WAIT" ]; then echo "busy"; return; fi
    sleep 10; waited=$((waited + 10))
  done
  echo "idle"
}

printf 'file\tentity\tclock\tseconds\tticks\tticks_per_s\tedges\tclock_hz\tload1\tstate\n' > "$OUT"
{ find "$PRACTICE" -name solution.vhdl; [ -d "$CLI_DESIGNS" ] && find "$CLI_DESIGNS" -maxdepth 1 -name '*.vhd*'; } | sort |
while read -r f; do
  state=$(wait_idle)
  load=$(load1)
  line=$($KB bench --design "$f" --seconds "$SECS" 2>&1 | tail -1)
  case "$line" in
    *ticks/s*) printf '%s\t%s\t%s\t%s\n' "${f#$HERE/../}" "$(cut -f2- <<<"$line")" "$load" "$state" >> "$OUT" ;;
    *) printf '%s\tERROR\t%s\t%s\t%s\n' "${f#$HERE/../}" "$(tr '\t\n' '  ' <<<"$line")" "$load" "$state" >> "$OUT" ;;
  esac
done
busy=$(awk -F'\t' 'NR > 1 && $NF == "busy"' "$OUT" | wc -l | tr -d ' ')
echo "$(($(wc -l < "$OUT") - 1)) designs -> $OUT${MAX_LOAD:+ ($busy measured while busy: load stayed ≥ $MAX_LOAD for $IDLE_WAIT s)}"
