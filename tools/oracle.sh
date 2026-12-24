#!/bin/sh
# The virtual FPGA's oracle (host/Kmila.Hardware.Oracle) in a container with GHDL 6 and yosys, like the CI's
# kvfpga-oracle job (D-HW6: development and CI only). Runs where docker is (the homelab); the tree above KmilaHardware
# must hold its read-only siblings (App/Kmila, Interpreter, …) and SimulatorBench, as in ~/Documents/Kmila-9s/wt-hw.
#   tools/oracle.sh census --cases ../SimulatorBench/Cases --out census.tsv
#   tools/oracle.sh cells --out conformance/kvfpga/cells.txt
#   tools/oracle.sh regen --cases ../SimulatorBench/Cases [--check]     (conformance/kvfpga/bench/)
#   tools/oracle.sh blocks [--check]                                    (conformance/kvfpga/blocks/)
#   tools/oracle.sh tristate [--check]                                  (conformance/kvfpga/tristate/)
# Arguments go to the oracle as they are; paths are relative to KmilaHardware.
set -eu
here=$(cd "$(dirname "$0")/.." && pwd)
tree=$(dirname "$here")
for sibling in App/Kmila Interpreter Parser SimulatorBench; do
    [ -d "$tree/$sibling" ] || { echo "oracle.sh: $tree/$sibling is missing: the oracle builds against the read-only siblings next to KmilaHardware (rule 37)" >&2; exit 2; }
done
docker build -q -t kmila-hw-oracle -f "$here/tools/oracle.Dockerfile" "$here/tools" > /dev/null
cache="$HOME/.cache/kmila-hw-oracle"
mkdir -p "$cache/nuget" "$cache/artifacts"
# Own user, HOME, NuGet cache and build output (--artifacts-path): nothing is written as root into the tree, the
# tree's bin/obj (the host's own builds, e.g. the HIL tests on the homelab) are not touched, and restores and builds
# are kept between runs.
exec docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e NUGET_PACKAGES=/nuget \
    -v "$cache/nuget:/nuget" -v "$cache/artifacts:/artifacts" -v "$tree:/w" -w /w/KmilaHardware \
    kmila-hw-oracle sh -c '
        # The siblings build with their own warnings: only errors are shown here.
        dotnet build -c Release -p:TargetFrameworks=net10.0 --artifacts-path /artifacts -v q -clp:ErrorsOnly -nologo host/Kmila.Hardware.Oracle &&
        dotnet run -c Release -p:TargetFrameworks=net10.0 --artifacts-path /artifacts --no-build --project host/Kmila.Hardware.Oracle -- "$@"' oracle "$@"
