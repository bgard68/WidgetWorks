#!/usr/bin/env bash
# Waits until a health URL is answered by one particular build, and says whether that build is well.
#
# After a deploy, Azure lets the old process answer until the new one is up. A check that accepts
# any 200 can pass before the new build has started: on 2026-11-23 it passed within a second, just
# before the site went down. So only an answer that names the new build counts.
#
#   ./scripts/wait-for-build.sh <health url> <build id>
#
# Exit codes, so the caller can decide what to do with the app:
#   0  the new build is healthy
#   1  the new build is unhealthy, or nothing healthy answered in time
#   2  an earlier build is still answering, and it is healthy
#
# WAIT_SECONDS is how long to keep asking (default 360), POLL_SECONDS the pause between tries.

set -euo pipefail

URL="${1:?the health URL}"
BUILD_ID="${2:?the build id to wait for}"
WAIT_SECONDS="${WAIT_SECONDS:-360}"
POLL_SECONDS="${POLL_SECONDS:-6}"

if [[ ! "$BUILD_ID" =~ ^[0-9A-Za-z.-]+$ ]]; then
  printf '::error::Not a usable build id: %q\n' "$BUILD_ID"
  exit 1
fi

DEADLINE=$(($(date +%s) + WAIT_SECONDS))
SEEN_EARLIER_BUILD=0
EXTRA_TRIES=3
while :; do
  # A refused or timed-out request makes curl fail. That is normal while the app starts, and the
  # status then reads 000, so it is one more "not yet" rather than an error.
  answer="$(curl -s --max-time 20 -w '\n%{http_code}' "$URL" || true)"
  code="${answer##*$'\n'}"

  # Only the app itself can name its build. Azure's own 503 page cannot.
  if [[ "$answer" == *"\"build\":\"$BUILD_ID\""* ]]; then
    case "$code" in
      200) echo "healthy: build $BUILD_ID is answering"; exit 0 ;;
      503) echo "::error::HTTP 503 from the new build: it started but could not prepare its database. The app's log has the reason, if logging is on (docs/handbook/09-runbook.md)."
           exit 1 ;;
    esac
  fi

  # The body is never printed: it comes from outside and could forge a log line.
  if [[ "$code" == 200 ]]; then
    echo "  200, but not from the new build yet"
    SEEN_EARLIER_BUILD=1
  else
    printf '  %q\n' "$code"
  fi

  if (($(date +%s) >= DEADLINE)); then
    # The last answer decides whether the caller stops the app. If an earlier build was well, one
    # lost answer must not take the site down, so ask a few more times before believing it.
    if [[ "$code" == 200 || "$SEEN_EARLIER_BUILD" == 0 || "$EXTRA_TRIES" == 0 ]]; then break; fi
    EXTRA_TRIES=$((EXTRA_TRIES - 1))
  fi
  sleep "$POLL_SECONDS"
done

if [[ "$code" == 200 ]]; then
  echo "::error::The new build did not answer within $WAIT_SECONDS seconds. An earlier build is still answering and is healthy, but the new files are already in place, so a restart could start the new build. Deploy again, or deploy a fix, soon."
  exit 2
fi
printf "::error::The new build did not answer within %s seconds (last status %q). A 503 here means that the app could not start, or that it could not reach its database. The app's log says which, if logging is on (docs/handbook/09-runbook.md).\n" "$WAIT_SECONDS" "$code"
exit 1
