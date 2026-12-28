#!/usr/bin/env bash
set -euo pipefail

script_dir="$(dirname "${BASH_SOURCE[0]}")"
windows_dir="$(cd "$script_dir/.." && pwd)"
configuration=Release
out=
for arg in "$@"; do
    case "$arg" in
        --test) configuration=Debug ;;
        -*) echo "Usage: $0 [--test] [out]" >&2; exit 2 ;;
        *)
            [[ -z "$out" ]] || { echo "Usage: $0 [--test] [out]" >&2; exit 2; }
            out="$arg"
            ;;
    esac
done

if [[ -z "$out" ]]; then
    out="$windows_dir/../dist/windows"
    [[ "$configuration" != Debug ]] || out="$out-test"
fi
mkdir -p -- "$out"
out="$(cd -- "$out" && pwd)"
stage="$(mktemp -d "$out/package.XXXXXX")"
app="$stage/AgentsSessionHopper"
zip_name=AgentsSessionHopper-win-x64.zip

cd "$windows_dir"
publish=(-c "$configuration" -v q -m:1 --disable-build-servers
         -p:DebugType=None -p:DebugSymbols=false -p:CopyOutputSymbolsToPublishDirectory=false)

dotnet publish src/App "${publish[@]}" -r win-x64 --self-contained -o "$app" \
    -p:PublishSingleFile=false -p:PublishTrimmed=false -p:PublishReadyToRun=false
dotnet publish src/Cli "${publish[@]}" -p:PublishProfile=win -o "$stage/cli" \
    -p:IncludeNativeLibrariesForSelfExtract=true

[[ -f "$app/AgentsSessionHopper.exe" ]]
cp "$stage/cli/sessionhopper.exe" install/install.ps1 install/uninstall.ps1 install/README.md "$app/"

cd "$stage"
if command -v zip >/dev/null 2>&1; then
    zip -q -r "$zip_name" AgentsSessionHopper
else # Git Bash on Windows
    "$SYSTEMROOT/System32/tar.exe" -a -c -f "$zip_name" AgentsSessionHopper
fi
if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$zip_name" > SHA256SUMS
else
    shasum -a 256 "$zip_name" > SHA256SUMS
fi
printf '%s\n' "$stage/$zip_name" "$stage/SHA256SUMS"
