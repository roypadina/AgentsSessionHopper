#!/bin/bash
# Builds the Windows tests here and runs them on a Windows PC over ssh: no screen, no account, no network needed there.
#
#   Scripts/pc-tests.sh [<ssh host>] [options for the test program]     the host may also be in ASH_WINDOWS_HOST
#   Scripts/pc-tests.sh my-pc --filter-class '*ToolTests'
#
# The PC needs the .NET 10 runtime; the tests with the real Claude Code also need it in %USERPROFILE%\.local\bin (or ASH_BENCH_CLAUDE).
# The engine in them is the file we ship. ASH_PUBLISH="-c Release -r win-x64 --no-self-contained" takes another build instead.
# Everything lives in one new folder under its temp folder, which is removed at the end. Its Claude setup is not touched.
set -euo pipefail
if [ $# -gt 0 ] && [ "${1#-}" = "$1" ]; then host=$1; shift; else host=${ASH_WINDOWS_HOST:-}; fi
[ -n "$host" ] || { echo "usage: $0 <ssh host> [test options], or set ASH_WINDOWS_HOST" >&2; exit 2; }
cd "$(dirname "$0")/.."

dotnet build tests/Windows/Windows.Tests.csproj -c Release -r win-x64 --no-self-contained -v q -m:1 --disable-build-servers -clp:ErrorsOnly
publish=${ASH_PUBLISH:--p:PublishProfile=win}
engine="artifacts/engine-$(printf %s "$publish" | cksum | cut -d" " -f1)"
# shellcheck disable=SC2086 # several options
dotnet publish src/Cli $publish -o "$engine/engine" -v q -m:1 --disable-build-servers -clp:ErrorsOnly
# Another build, for the tests that replace the program while it runs. An older one will do.
next=artifacts/engine-next
[ -f "$next/engine-next/sessionhopper.exe" ] || dotnet publish src/Cli -p:PublishProfile=win -p:Version=99.0.0 -p:PublishTrimmed=false -o "$next/engine-next" -v q -m:1 --disable-build-servers -clp:ErrorsOnly

temp=$(ssh "$host" 'echo %TEMP%' | tr -d '\r')
case "$temp" in [A-Za-z]:\\*) ;; *) echo "no temp folder on $host: $temp" >&2; exit 1;; esac
dir="$temp\\ash bench run $$-$RANDOM"
trap 'ssh "$host" "rmdir /s /q \"$dir\"" || echo "still on $host: $dir" >&2' EXIT
ssh "$host" "mkdir \"$dir\\t\""
# COPYFILE_DISABLE: no Mac side files in the archive.
COPYFILE_DISABLE=1 tar -C tests/Windows/bin/Release/net10.0/win-x64 --exclude ./engine -cf - . | ssh "$host" "cd /d \"$dir\" && tar -xf -"
COPYFILE_DISABLE=1 tar -C "$PWD/$engine" -cf - engine -C "$PWD/$next" engine-next | ssh "$host" "cd /d \"$dir\" && tar -xf -"

options=""
for o in "$@"; do options="$options \"$o\""; done
code=0
ssh "$host" "set \"TMP=$dir\\t\"&& set \"TEMP=$dir\\t\"&& set \"ASH_BENCH_NOTES=$dir\\notes.txt\"&& set TESTINGPLATFORM_TELEMETRY_OPTOUT=1&& \"$dir\\SessionHopper.Windows.Tests.exe\" --progress off$options" || code=$?
echo "--- notes"
ssh "$host" "if exist \"$dir\\notes.txt\" type \"$dir\\notes.txt\"" | tr -d '\r'
left=$(ssh "$host" "dir /b \"$dir\\t\"" 2>/dev/null | tr -d '\r')
[ -z "$left" ] || { echo "a test left its folder behind: $left" >&2; [ $code -ne 0 ] || code=1; }
exit $code
