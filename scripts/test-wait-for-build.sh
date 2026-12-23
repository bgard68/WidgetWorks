#!/usr/bin/env bash
# Tests wait-for-build.sh with stand-ins for curl and the clock. The deploy workflow runs this
# before deploying.
#
#   ./scripts/test-wait-for-build.sh

set -euo pipefail

SCRIPT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/wait-for-build.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FAILED=0

# Each request takes the next line of $WORK/answers, and the last line repeats. A line is
# "<status> <body>"; status 000 also fails, as curl does when nothing answers.
curl() {
  local n answers line
  n=$(($(<"$WORK/count") + 1))
  echo "$n" > "$WORK/count"
  mapfile -t answers < "$WORK/answers"
  line="${answers[n <= ${#answers[@]} ? n - 1 : ${#answers[@]} - 1]}"
  printf '%b\n%s' "${line#* }" "${line%% *}"
  [[ "${line%% *}" != 000 ]]
}

# A clock that only sleep moves, so the result never depends on how fast the machine is.
date() { echo "$(<"$WORK/clock")"; }
sleep() {
  local now=$(($(<"$WORK/clock") + $1))
  echo "$now" > "$WORK/clock"
}

export WORK
export -f curl date sleep

NEW='{"status":"ok","build":"new.1.1"}'
OLD='{"status":"ok","build":"old.1.1"}'
BEFORE_THIS_CHANGE='{"status":"ok"}'
NEW_BAD='{"status":"unhealthy","build":"new.1.1"}'
OLD_BAD='{"status":"unhealthy","build":"old.1.1"}'
AZURE_503='<html>Service Unavailable</html>'

# expect <name> <exit code> <text the output must contain> <answer>...
# With these times the script asks at 0, 5, 10, 15 and 20 seconds: five answers before the deadline.
WAIT_FOR=new.1.1
expect() {
  local name="$1" want="$2" text="$3" got=0 out
  shift 3
  printf '%s\n' "$@" > "$WORK/answers"
  echo 0 > "$WORK/count"
  echo 0 > "$WORK/clock"
  out="$(WAIT_SECONDS=20 POLL_SECONDS=5 bash "$SCRIPT" https://example.test/health "$WAIT_FOR" 2>&1)" || got=$?
  if [[ "$got" != "$want" || "$out" != *"$text"* || "$out" == *forged* ]]; then
    printf 'FAILED: %s: wanted exit %s, got %s: %q\n' "$name" "$want" "$got" "$out"
    FAILED=1
  fi
}

expect 'new build answers at once' 0 'healthy: build new.1.1' "200 $NEW"

# The gap this closes: a healthy old build must not count as the new one.
expect 'old build, then new' 0 'healthy: build new.1.1' "200 $OLD" "200 $OLD" "200 $NEW"
expect 'build from before builds were named, then new' 0 'healthy' "200 $BEFORE_THIS_CHANGE" "200 $NEW"
expect 'old build for ever' 2 'An earlier build is still answering' "200 $OLD"
expect 'old build, then new one unhealthy' 1 'HTTP 503 from the new build' "200 $OLD" "503 $NEW_BAD"
expect 'old build, then nothing starts' 1 'could not start' "200 $OLD" "000 " "503 $AZURE_503"
expect 'another build whose id starts the same' 2 'An earlier build is still answering' '200 {"status":"ok","build":"new.1.10"}'

# One lost answer at the deadline must not get a site that works stopped.
expect 'old build, one lost answer at the deadline' 2 'An earlier build is still answering' \
  "200 $OLD" "200 $OLD" "200 $OLD" "200 $OLD" "000 " "200 $OLD"

# Azure can answer 503 while it swaps processes, so only the new build's own 503 is final.
expect 'Azure 503 during the swap' 0 'healthy' "503 $AZURE_503" "000 " "200 $NEW"
expect 'old build unhealthy, new one well' 0 'healthy' "503 $OLD_BAD" "200 $NEW"

expect 'nothing answers' 1 'last status 000' '000 '
expect 'stopped app' 1 'last status 403' '403 <html>stopped</html>'
expect 'body tries to forge a log line' 1 'last status 500' '500 x\n::warning::forged'
WAIT_FOR='new 1*'
expect 'unusable build id' 1 'Not a usable build id' "200 $NEW"

if [[ "$FAILED" -ne 0 ]]; then
  echo "::error::wait-for-build.sh does not behave as specified"
  exit 1
fi
echo "wait-for-build.sh: all cases passed"
