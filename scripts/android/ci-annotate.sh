#!/usr/bin/env bash
# Turns a CI step's log into annotations on the run (.github/workflows/phone.yml): each failed check
# or compile error as an error, the step's verdict as a notice. A session that cannot open the
# run's log can still read these, through the commit's check runs. Exits with the step's own code.
#
# Usage:  scripts/android/ci-annotate.sh <log> <exit-code> <title>
log="$1"; code="$2"; title="$3"
esc() { local s="${1//'%'/%25}"; s="${s//$'\r'/}"; printf '%s' "$s"; }
errors="$(grep -E '(^|[^A-Z])FAIL |CRASHED|NO VERDICT|: error |error [A-Z]+[0-9]+:|Build FAILED|^\s*Failed [A-Za-z_]|did not boot|install failed' "$log" | grep -v 'VERDICT FAIL (' | head -n 10)"
if [ -n "$errors" ]; then
    while IFS= read -r line; do echo "::error title=$title::$(esc "$line")"; done <<< "$errors"
elif [ "$code" != 0 ]; then
    tail -n 6 "$log" | while IFS= read -r line; do [ -n "$line" ] && echo "::error title=$title::$(esc "$line")"; done
fi
summary="$(grep -E 'PASS  Play runs in real time|PHONE CHECK:|VERDICT (PASS|FAIL)|^signature |^built |booted after|Passed!|Failed!|Total tests:|Test run summary|total: |failed: |succeeded: |skipped: |^skipped [0-9]' "$log" | tail -n 4 | tr '\n' ' ')"
[ -n "$summary" ] && echo "::notice title=$title::$(esc "$summary")"
exit "$code"
