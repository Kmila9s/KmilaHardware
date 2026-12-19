#!/bin/sh
# Installs kmila-board under PREFIX (default ~/kmila-hw/bin): the published CLI in PREFIX/app and a launcher
# PREFIX/kmila-board, so `PREFIX/kmila-board …` works from anywhere (and over `ssh -t HOST PREFIX/kmila-board …`).
# Needs the .NET 10 SDK (dotnet on PATH or in ~/.dotnet). Linux and macOS.
set -eu
here=$(cd "$(dirname "$0")/.." && pwd)
prefix=${1:-"$HOME/kmila-hw/bin"}
if command -v dotnet > /dev/null 2>&1; then dotnet=$(command -v dotnet); else dotnet="$HOME/.dotnet/dotnet"; fi
[ -x "$dotnet" ] || { echo "install-cli: no dotnet on PATH nor in ~/.dotnet: install the .NET 10 SDK first." >&2; exit 1; }
mkdir -p "$prefix"
"$dotnet" publish "$here/host/kmila-board" -c Release -p:TargetFrameworks=net10.0 -o "$prefix/app" --nologo -v quiet
cat > "$prefix/kmila-board" <<LAUNCHER
#!/bin/sh
# kmila-board, installed by KmilaHardware/tools/install-cli.sh.
export DOTNET_ROOT="$(dirname "$dotnet")"
exec "$dotnet" "$prefix/app/kmila-board.dll" "\$@"
LAUNCHER
chmod +x "$prefix/kmila-board"
echo "kmila-board installed: $prefix/kmila-board"
