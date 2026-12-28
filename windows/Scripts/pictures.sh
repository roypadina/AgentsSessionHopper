#!/bin/bash
# Draws every screen of the Windows app on a Windows PC over ssh, light and dark, and brings the PNG files back. Nothing appears on its screen.
#
#   Scripts/pictures.sh [<ssh host>] <folder for the pictures> [part of a name ...]     the host may also be in ASH_WINDOWS_HOST
#
# The PC needs the .NET 10 Desktop Runtime. Everything lives in one new folder under its temp folder, which is removed at the end.
set -euo pipefail
if [ -n "${ASH_WINDOWS_HOST:-}" ]; then host=$ASH_WINDOWS_HOST; else host=${1:-}; shift || true; fi
out=${1:-}; shift || true
[ -n "$host" ] && [ -n "$out" ] || { echo "usage: $0 <ssh host> <folder> [names], or set ASH_WINDOWS_HOST" >&2; exit 2; }
mkdir -p "$out"; out=$(cd "$out" && pwd)
cd "$(dirname "$0")/.."

dotnet build tests/Pictures/Pictures.csproj -c Release -r win-x64 --no-self-contained -v q -m:1 --disable-build-servers -clp:ErrorsOnly
temp=$(ssh "$host" 'echo %TEMP%' | tr -d '\r')
case "$temp" in [A-Za-z]:\\*) ;; *) echo "no temp folder on $host: $temp" >&2; exit 1;; esac
dir="$temp\\ash pictures $$-$RANDOM"
trap 'ssh "$host" "rmdir /s /q \"$dir\"" || echo "still on $host: $dir" >&2' EXIT
ssh "$host" "mkdir \"$dir\\out\""
COPYFILE_DISABLE=1 tar -C tests/Pictures/bin/Release/net10.0-windows/win-x64 -cf - . | ssh "$host" "cd /d \"$dir\" && tar -xf -"
names=""
for n in "$@"; do names="$names \"$n\""; done
code=0
ssh "$host" "cd /d \"$dir\" && Pictures.exe out$names" || code=$?
ssh "$host" "cd /d \"$dir\\out\" && tar -cf - ." | tar -C "$out" -xf -
exit $code
