# Sourced by tools/fpga-bench.sh and tools/fpga-board-bench.sh: the bench's FPGA cases and the .kbit of each one.
# Needs BENCH (conformance/kvfpga/bench) and KB (the kmila-board command).

# The cases the oracle made a netlist for (index.tsv's "ok" rows), one per line.
fpga_cases() { awk -F'\t' 'NR > 2 && $3 == "ok" { print $1 }' "$BENCH/index.tsv"; }

# Compiles case $1 into the .kbit $2, without pins (its inputs stay at 0), and checks it has an input named like a
# clock. Returns 0 when it is ready; 1 with the error's first line on stdout; 2 (a note on stderr) for a design without
# such an input (combinational, or a clock under another name): it has no cycles to measure, and the PC says so before
# it runs.
fpga_case_kbit() {
  local c=$1 kbit=$2 out
  out=$($KB fpga build --netlist "$BENCH/$c.json.gz" --out "$kbit" 2>&1) || { head -1 <<<"$out" | tr '\t' ' '; return 1; }
  out=$($KB fpga sim --kbit "$kbit" --cycles 1 --every 0 2>&1 >/dev/null)
  case "$out" in
    *"named like a clock"*) echo "$(basename "$0"): $c: no input named like a clock, left out" >&2; return 2 ;;
    *"cycles/s"*) return 0 ;;
    *) head -1 <<<"$out" | tr '\t' ' '; return 1 ;;
  esac
}
