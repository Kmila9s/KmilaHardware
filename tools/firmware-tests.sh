#!/bin/sh
# Runs the firmware's PC-side tests (pio test -e native -e native_crypto) in a container like the CI's firmware job,
# on a machine without libmbedtls-dev (the homelab). Extra arguments go to pio test (e.g. -f test_link).
# The build goes to a throwaway workspace: the tree's own .pio (the board builds) is not touched.
set -eu
here=$(cd "$(dirname "$0")/.." && pwd)
docker build -q -t kmila-hw-firmware-tests -f "$here/tools/firmware-tests.Dockerfile" "$here/tools" > /dev/null
mkdir -p "$HOME/.cache/kmila-hw-pio"
exec docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e PLATFORMIO_CORE_DIR=/pio \
    -e PLATFORMIO_WORKSPACE_DIR=/tmp/workspace -v "$HOME/.cache/kmila-hw-pio:/pio" -v "$here:/w" -w /w/firmware \
    kmila-hw-firmware-tests pio test -e native -e native_crypto "$@"
