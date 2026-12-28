#!/bin/bash
# The Mac's integration tests, driving the C# engine: windows/Scripts/parity.sh [--filter <regex>] [--slow] [--no-build] [--program <path>]
# Runs on a Mac. The tests start a fake `claude` in temp folders; no real Claude Code, no sign-in, no network.
#   --filter    only tests whose Class/name matches, e.g. 'ShimTests|test_F0'
#   --slow      also the slow tier (ASH_QA_SLOW)
#   --no-build  use what the last run built
#   --program   drive this program instead (the Swift one shows what the tests say about it)
# Exit 1 when a test fails that no list in parity-lists/ excuses. Every run has a folder of its own in
# windows/artifacts/parity, with the result of every test in results.txt. This script removes nothing.
set -uo pipefail
win=$(cd "$(dirname "$0")/.." && pwd)
cd "$win/.." || exit 2
[ "$(uname)" = Darwin ] || { echo "parity.sh runs on a Mac" >&2; exit 2; }

filter=. ; slow= ; build=1; program=
while [ $# -gt 0 ]; do
    case "$1" in
        --filter) filter=${2:?--filter needs a regex}; shift 2 ;;
        --slow) slow=1; shift ;;
        --no-build) build=; shift ;;
        --program) program=${2:?--program needs a path}; shift 2 ;;
        *) sed -n '2,10p' "$0" >&2; exit 2 ;;
    esac
done

# A session's own variables must never reach the tests (they would point at the real state folder).
for v in $(env | sed -nE 's/^((CLAUDE_|SESSIONHOPPER_)[A-Za-z0-9_]*|CLAUDECODE)=.*/\1/p'); do unset "$v"; done

out=$win/artifacts/parity
run=$out/run-$(date +%Y%m%d-%H%M%S)-$$
mkdir -p "$run"
if [ -z "$program" ]; then
    program=$out/bin/sessionhopper
    if [ -n "$build" ]; then
        # Native code, for two reasons: the tests start the program for every hook and have time limits, and only a native program
        # sees the name of the link it was started through (the shim). Files of its own, so the normal build keeps its state.
        # No package audit: this program only runs these tests, and the audit asks the network. The normal build keeps it.
        [ "$(uname -m)" = arm64 ] && rid=osx-arm64 || rid=osx-x64
        dotnet publish "$win/src/Cli/Cli.csproj" -c Release -r "$rid" -p:PublishAot=true -p:NuGetAudit=false --artifacts-path "$out/build" -o "$out/bin" \
            -v q --disable-build-servers > "$run/publish.log" 2>&1 || { grep -E 'error|warning' "$run/publish.log" | sort -u | head -30; echo "the C# program does not build: $run/publish.log"; exit 1; }
    fi
fi
[ -x "$program" ] || { echo "no program at $program" >&2; exit 2; }
if [ -n "$build" ]; then
    swift build --build-tests -j 4 > "$run/swift-build.log" 2>&1 || { grep error: "$run/swift-build.log" | head; exit 1; }
fi

# "Class/test  # reason" -> "list|Class/test|reason"
excused=$run/lists.txt
for l in unix-only left-out fixed-on-windows; do
    sed -nE "s/^([A-Za-z0-9]+\/[A-Za-z0-9_]+)[[:space:]]*#[[:space:]]*(.+)$/$l|\1|\2/p" "$win/Scripts/parity-lists/$l.txt"
done > "$excused"
all=$run/all.txt
swift test list --skip-build 2>/dev/null | sed -n 's/^SessionHopperIntegrationTests\.//p' | grep -v '^QASelfTests/' > "$all"
bad=$(cut -d'|' -f2 "$excused" | sort | comm -23 - <(sort "$all"))
[ -z "$bad" ] || { echo "parity-lists name tests that do not exist: $bad"; exit 1; }
[ -s "$all" ] || { echo "the Swift tests are not built"; exit 1; }

# These are not run at all: the program does not have what they test.
skip=$(grep -E '^(unix-only|left-out)\|' "$excused" | cut -d'|' -f2 | paste -sd'|' -)
picked=$run/picked.txt
grep -E "$filter" "$all" | grep -vxE "${skip:-nothing}" > "$picked"
[ -s "$picked" ] || { echo "no test matches $filter"; exit 2; }

marks=$run/marks.txt; xml=$run/tests.xml; log=$run/tests.log
: > "$marks"
start=$(date +%s)
ASH_TEST_BIN=$program ASH_QA_RESULTS=$marks ASH_QA_SLOW=${slow:-0} swift test --skip-build --parallel --num-workers "${ASH_QA_WORKERS:-4}" --xunit-output "$xml" \
    --filter "^SessionHopperIntegrationTests\.($(paste -sd'|' "$picked"))\$" > "$log" 2>&1

# A test that crashes cleans nothing up: its fake claude runs on. Ours are the folders whose claude was started by this very program; other
# test runs on this Mac use the same place. A process is ended by its id, and only when it still is that folder's claude. The folder stays:
# it shows what happened, and the system clears its temp folder itself.
for d in "$(getconf DARWIN_USER_TEMP_DIR)"hopper-it-*; do
    grep -qsxF "SESSIONHOPPER_BIN=$program" "$d"/env-* || continue
    for pid in $(cat "$d/pids"); do
        case "$(ps -o command= -p "$pid")" in *"/${d##*/}/claude"*) kill -9 "$pid" ;; esac
    done
    echo "left by a test that crashed: $d"
done

[ -f "$xml" ] || { tail -20 "$log"; echo "the tests did not run: $log"; exit 1; }

# A test with two known bugs that are both fixed here has two failures, and the suite calls that FAIL. When every failure is "expected, but it
# did not happen", it is an unexpected pass like any other.
awk '/: error: -\[/ { match($0, /-\[[^]]*\]/); t = substr($0, RSTART, RLENGTH); n[t]++; if (/ : Expected failure .* but none recorded$/) none[t]++ }
    END { for (t in n) if (n[t] > 1 && n[t] == none[t]) print "log XPASS " t }' "$log" >> "$marks"

# marks.txt knows expected failures, unexpected passes and skipped tests of the QA suite; tests.xml knows pass and fail of all.
awk -F'|' -v secs=$(( $(date +%s) - start )) -v results="$run/results.txt" '
    FILENAME == ARGV[1] { list[$2] = $1; either[$2] = ($3 ~ /^either:/); if ($1 != "fixed-on-windows") left[++x] = "    " $2 "  (" $1 ": " $3 ")"; next }
    FILENAME == ARGV[2] { split($0, w, /[][ ]+/); sub(/^SessionHopperIntegrationTests\./, "", w[4]); mark[w[4] "/" w[5]] = w[2]; next }
    FILENAME == ARGV[3] {
        if (match($0, /classname="[^"]*"/)) { c = substr($0, RSTART + 11, RLENGTH - 12); sub(/^SessionHopperIntegrationTests\./, "", c)
            match($0, / name="[^"]*"/); cur = c "/" substr($0, RSTART + 7, RLENGTH - 8); seen[cur] = 1 }
        if ($0 ~ /<(failure|error)/) failed[cur] = 1
        next
    }
    {
        t = $1; m = mark[t]; fixed = (t in list) && list[t] == "fixed-on-windows"
        if (!(t in seen)) r = "no result"
        else if (m == "XPASS") r = fixed ? "fixed here" : "unexpected pass"
        else if (t in failed) r = "failed"
        else if (m == "XFAIL") r = fixed && !either[t] ? "not fixed" : "known bug"
        else if (m == "SKIP") r = "skipped"
        else r = "passed"
        n[r]++; names[r] = names[r] "\n    " t; total++
        printf "%-15s %s\n", r, t > results
    }
    END {
        printf "parity: %d tests in %dm%02ds\n", total, secs / 60, secs % 60
        k = split("passed|fixed here|known bug|skipped|failed|no result|unexpected pass|not fixed", order, "|")
        note["fixed here"] = "a bug of the Mac engine that must not be in this one (fixed-on-windows.txt)"
        note["known bug"] = "fails as on the Mac"
        note["skipped"] = "slow tier: --slow"
        note["unexpected pass"] = "a known bug of the Mac engine that this one does not have: port it, or put it in fixed-on-windows.txt"
        note["not fixed"] = "fixed-on-windows.txt says this one must pass"
        for (i = 1; i <= k; i++) { r = order[i]; if (n[r]) printf "  %-15s %3d  %s%s\n", r, n[r], note[r], names[r] }
        if (x) { printf "  %-15s %3d\n", "not run", x; for (i = 1; i <= x; i++) print left[i] }
        exit n["failed"] + n["no result"] + n["unexpected pass"] + n["not fixed"] > 0
    }' "$excused" "$marks" "$xml" "$picked"
rc=$?
echo "folder: $run"
exit $rc
