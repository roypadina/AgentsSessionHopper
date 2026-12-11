#!/bin/bash
# Switch QA suite runner: Scripts/qa.sh [fast|full|live] [--filter <regex>] [-- <live args>]
# Summary per scenario ID (docs/qa/switch-test-plan.md). Needs only bash, sed and awk (plus swift).
set -uo pipefail
cd "$(dirname "$0")/.." || exit 2

tier=fast
filter=
live_args=()
if [ $# -gt 0 ] && [[ "$1" != -* ]]; then tier=$1; shift; fi
while [ $# -gt 0 ]; do
    case "$1" in
        --filter) filter=${2:-}; shift 2 ;;
        --) shift; live_args=("$@"); break ;;
        *) echo "usage: Scripts/qa.sh [fast|full|live] [--filter <regex>] [-- <live args>]" >&2; exit 2 ;;
    esac
done

# A session's own variables must never reach the tests (they would point at the real state dir).
for v in $(env | sed -nE 's/^((CLAUDE_CODE_|SESSIONHOPPER_)[A-Za-z0-9_]*|CLAUDECODE|CLAUDE_CONFIG_DIR)=.*/\1/p'); do unset "$v"; done

log="${TMPDIR:-/tmp}/ash-qa-$tier.log"
results=$(mktemp)
export ASH_QA_RESULTS=$results
trap 'rm -f "$results"' EXIT

case "$tier" in
    fast|full) ;;
    live)
        if [ "${ASH_QA_LIVE:-}" != 1 ] || [ ${#live_args[@]} -lt 2 ]; then
            echo "live tier: set ASH_QA_LIVE=1 and pass at least 2 profile dirs after --" >&2; exit 2
        fi
        echo "live tier spends real Claude usage on the given profiles"
        export ASH_LIVE=1   # switch-contract.py refuses to run without it
        swift build || exit 1
        rc=0
        for s in interactive-swaps.py run-swaps.sh switch-contract.py; do
            [ -f "Scripts/live/$s" ] || continue
            echo "== $s"
            case "$s" in *.py) python3 "Scripts/live/$s" "${live_args[@]}" || rc=1 ;; *) bash "Scripts/live/$s" "${live_args[@]}" || rc=1 ;; esac
        done
        exit $rc ;;
    *) echo "unknown tier: $tier" >&2; exit 2 ;;
esac

[ "$tier" = full ] && export ASH_QA_SLOW=1
start=$(date +%s)
swift test --parallel --num-workers "${ASH_QA_WORKERS:-4}" ${ASH_QA_SCRATCH:+--scratch-path "$ASH_QA_SCRATCH"} ${filter:+--filter "$filter"} > "$log" 2>&1
rc=$?
secs=$(( $(date +%s) - start ))

selftest=${ASH_QA_SELFTEST:-0}
awk -v tier="$tier" -v rc="$rc" -v secs="$secs" -v selftest="$selftest" '
    $1 ~ /^ZZ-/ && selftest != "1" { next }
    { n++; c[$2]++; ids[$2] = ids[$2] " " $1 }
    END {
        printf "QA %s: %d scenario tests in %dm%02ds (swift test exit %d)\n", tier, n, secs / 60, secs % 60, rc
        split("PASS XFAIL XPASS FAIL SKIP", order, " ")
        note["XFAIL"] = "(open bugs: still failing as expected)"
        note["XPASS"] = "(fixed: remove the knownBug wrapper)"
        for (i = 1; i <= 5; i++) {
            k = order[i]
            list = (k == "PASS" ? "" : ids[k])
            if (length(list) > 120) list = substr(list, 1, 120) " ..."
            printf "  %-6s %3d%s  %s\n", k, c[k] + 0, list, note[k]
        }
    }' "$results"

xpass=$(awk -v st="$selftest" '$2 == "XPASS" && !($1 ~ /^ZZ-/ && st != "1")' "$results" | wc -l)
fail=$(awk -v st="$selftest" '$2 == "FAIL" && !($1 ~ /^ZZ-/ && st != "1")' "$results" | wc -l)

# Coverage (strict): plan IDs vs test IDs. A test ID missing from the plan (orphan) or a plan ID with no test
# that is not marked "deferred" in the section 7 map (missing) is an error.
cov_err=0
plan=docs/qa/switch-test-plan.md
if [ -f "$plan" ]; then
    { sed -nE 's/^#### ([A-Z]+-[0-9]+[a-z]?) \|.*/\1/p' "$plan"; sed -n '/^## 7\./,$p' "$plan" | sed -nE 's/^\|[[:space:]]*([A-Z]+-[0-9]+[a-z]?)[[:space:]]*\|.*/\1/p'; } | sort -u > "$results.plan"
    grep -rhoE 'func test_[A-Z]+[0-9]+[a-z]?_' Tests | sed -E 's/func test_([A-Z]+)([0-9]+[a-z]?)_/\1-\2/' | grep -v '^ZZ-' | sort -u > "$results.tests"
    sed -n '/^## 7\./,$p' "$plan" | sed -nE 's/^\|[[:space:]]*([A-Z]+-[0-9]+[a-z]?)[[:space:]]*\|[[:space:]]*deferred.*/\1/p' | sort -u > "$results.def"
    orphans=$(comm -13 "$results.plan" "$results.tests" | tr '\n' ' ')
    missing=$(comm -23 "$results.plan" "$results.tests" | comm -23 - "$results.def" | tr '\n' ' ')
    total=$(wc -l < "$results.plan" | tr -d ' ')
    have=$(comm -12 "$results.plan" "$results.tests" | wc -l | tr -d ' ')
    echo "  coverage: $have/$total plan IDs have a test; missing: ${missing:-none}; orphans: ${orphans:-none}"
    [ -n "$orphans$missing" ] && cov_err=1
    rm -f "$results.plan" "$results.tests" "$results.def"
fi

if [ "$rc" -ne 0 ]; then
    grep -E 'error:|failed \(' "$log" | head -40
    echo "log: $log"
fi
[ "$rc" -ne 0 ] || [ "$xpass" -gt 0 ] || [ "$fail" -gt 0 ] || [ "$cov_err" -ne 0 ] && exit 1
exit 0
