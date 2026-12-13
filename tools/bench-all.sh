#!/usr/bin/env bash
# HW0: real-time ceiling of M-Puente. Runs `kmila-board bench` on every practice solution and every CLI design and
# writes one TSV line per design (docs/MEDICIONES.md). Usage: tools/bench-all.sh <kmila-board command> <seconds> <out.tsv>
# The designs come from the sibling read-only clone (../App/Kmila) and, when present, ../../Tests/baseline/cli-designs.
set -u
KB=${1:?kmila-board command, e.g. "dotnet host/kmila-board/bin/Release/net10.0/kmila-board.dll"}
SECS=${2:-2}
OUT=${3:-bench.tsv}
HERE=$(cd "$(dirname "$0")/.." && pwd)
PRACTICE="$HERE/../App/Kmila/Kmila.Shared/wwwroot/Practice"
CLI_DESIGNS="${CLI_DESIGNS:-$HERE/../../Tests/baseline/cli-designs}"
printf 'file\tentity\tclock\tseconds\tticks\tticks_per_s\tedges\tclock_hz\n' > "$OUT"
{ find "$PRACTICE" -name solution.vhdl; [ -d "$CLI_DESIGNS" ] && find "$CLI_DESIGNS" -maxdepth 1 -name '*.vhd*'; } | sort |
while read -r f; do
  line=$($KB bench --design "$f" --seconds "$SECS" 2>&1 | tail -1)
  case "$line" in
    *ticks/s*) printf '%s\t%s\n' "${f#$HERE/../}" "$(cut -f2- <<<"$line")" >> "$OUT" ;;
    *) printf '%s\tERROR\t%s\n' "${f#$HERE/../}" "$(tr '\t\n' '  ' <<<"$line")" >> "$OUT" ;;
  esac
done
echo "$(($(wc -l < "$OUT") - 1)) designs -> $OUT"
