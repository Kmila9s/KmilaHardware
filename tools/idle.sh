# Sourced by the measuring scripts (bench-all.sh, fpga-bench.sh): wait for an idle machine before each measurement.
# MAX_LOAD (optional, Linux): wait until the 1-minute load average is below MAX_LOAD. IDLE_WAIT (seconds, default 1800)
# bounds each wait; a measurement taken after the wait ran out is marked "busy" instead of being passed off as idle.
MAX_LOAD=${MAX_LOAD:-}
IDLE_WAIT=${IDLE_WAIT:-1800}

load1() { cut -d' ' -f1 /proc/loadavg 2>/dev/null || echo "-"; }

# Prints "idle" once the load is below MAX_LOAD, or "busy" when IDLE_WAIT ran out first ("-" without MAX_LOAD).
wait_idle() {
  [ -z "$MAX_LOAD" ] && { echo "-"; return; }
  if [ ! -r /proc/loadavg ]; then
    echo "$(basename "$0"): MAX_LOAD needs /proc/loadavg (Linux); measuring without waiting." >&2
    echo "-"; return
  fi
  local waited=0
  while awk -v l="$(load1)" -v m="$MAX_LOAD" 'BEGIN { exit !(l >= m) }'; do
    if [ "$waited" -ge "$IDLE_WAIT" ]; then echo "busy"; return; fi
    sleep 10; waited=$((waited + 10))
  done
  echo "idle"
}
