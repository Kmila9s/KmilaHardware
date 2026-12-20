#!/bin/sh
# The virtual FPGA's oracle (host/Kmila.Hardware.Oracle) in a container with GHDL 6 and yosys, like the CI's
# kvfpga-oracle job (D-HW6: development and CI only). Runs where docker is (the homelab); the tree above KmilaHardware
# must hold its read-only siblings (App/Kmila, Interpreter, …) and SimulatorBench, as in ~/Documents/Kmila-9s/wt-hw.
#   tools/oracle.sh census --cases ../SimulatorBench/cases --out census.tsv
# Arguments go to the oracle as they are; paths are relative to KmilaHardware.
set -eu
here=$(cd "$(dirname "$0")/.." && pwd)
tree=$(dirname "$here")
for sibling in App/Kmila Interpreter Parser SimulatorBench; do
    [ -d "$tree/$sibling" ] || { echo "oracle.sh: $tree/$sibling is missing: the oracle builds against the read-only siblings next to KmilaHardware (rule 37)" >&2; exit 2; }
done
docker build -q -t kmila-hw-oracle -f "$here/tools/oracle.Dockerfile" "$here/tools" > /dev/null
mkdir -p "$HOME/.cache/kmila-hw-oracle/nuget"
# Own user, HOME and NuGet cache: nothing is written as root into the tree, and restores are cached between runs.
exec docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e NUGET_PACKAGES=/nuget \
    -v "$HOME/.cache/kmila-hw-oracle/nuget:/nuget" -v "$tree:/w" -w /w/KmilaHardware \
    kmila-hw-oracle sh -c 'dotnet run -c Release -p:TargetFrameworks=net10.0 --project host/Kmila.Hardware.Oracle -- "$@"' oracle "$@"
