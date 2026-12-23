#!/usr/bin/env bash
# Tests deploy-api-azure.sh with stand-ins for az, dotnet, zip, curl and the clock. Nothing reaches
# Azure. The waiting itself is tested by test-wait-for-build.sh; this checks what surrounds it.
#
#   ./scripts/test-deploy-api-azure.sh

set -euo pipefail

SCRIPT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/deploy-api-azure.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FAILED=0

# Every call that matters is written to $WORK/calls, in order.
az() {
  echo "az $*" >> "$WORK/calls"
  case "$*" in
    "webapp config show "*) echo "$RUNTIME" ;;
    "webapp show "*) echo app.example.test ;;
    "webapp start "*) [[ "$START" == ok ]] ;;
  esac
}

dotnet() {
  echo "dotnet $*" >> "$WORK/calls"
  if [[ "$1" == msbuild ]]; then echo net11.0; return; fi
  local out='' id=''
  while (($#)); do
    case "$1" in
      -o) out="$2" ;;
      -p:SourceRevisionId=*) id="${1#*=}" ;;
    esac
    shift
  done
  echo "$id" > "$WORK/id"
  [[ "$STAMP" == ok ]] || id=lost
  echo "1.0.0+$id" > "$out/WidgetWorks.WebApi.dll"
  echo '{}' > "$out/appsettings.json"
}

zip() { echo "zip $*" >> "$WORK/calls"; }

# Each request takes the next line of $WORK/answers, and the last line repeats. A line is
# "<status> <body>", and NEW in it becomes the id this run was published with.
curl() {
  local n answers line
  n=$(($(<"$WORK/count") + 1))
  echo "$n" > "$WORK/count"
  mapfile -t answers < "$WORK/answers"
  line="${answers[n <= ${#answers[@]} ? n - 1 : ${#answers[@]} - 1]}"
  line="${line//NEW/$(<"$WORK/id")}"
  echo "curl" >> "$WORK/calls"
  printf '%s\n%s' "${line#* }" "${line%% *}"
}

# Only the waiting uses "date +%s"; the build id needs the real date.
date() { if [[ "$*" == +%s ]]; then echo "$(<"$WORK/clock")"; else command date "$@"; fi; }
sleep() {
  local now=$(($(<"$WORK/clock") + $1))
  echo "$now" > "$WORK/clock"
}

export WORK
export -f az dotnet zip curl date sleep

HEALTHY='200 {"status":"ok","build":"NEW"}'
OLD='200 {"status":"ok","build":"old.1.1","note":"secret-body"}'
UNHEALTHY='503 {"status":"unhealthy","build":"NEW","detail":"secret-body"}'
AZURE_503='503 '

# run <name> <exit code> <text the output must contain> <answer>...
# Then `called` and `not_called` look at what the script did.
run() {
  local want="$2" text="$3" got=0 out
  NAME="$1"
  shift 3
  printf '%s\n' "$@" > "$WORK/answers"
  echo 0 > "$WORK/count"
  echo 0 > "$WORK/clock"
  : > "$WORK/calls"
  out="$(APP=test-app RG=test-rg WAIT_SECONDS=10 POLL_SECONDS=5 RUNTIME="${RUNTIME-dotnet|11}" \
    START="${START-ok}" STAMP="${STAMP-ok}" bash "$SCRIPT" 2>&1)" || got=$?
  if [[ "$got" != "$want" || "$out" != *"$text"* ]]; then
    fail "wanted exit $want and '$text', got $got: $out"
  fi
  if [[ "$out" == *secret-body* ]]; then fail "the body of /health was printed"; fi
  # Whatever happens, this script leaves stopping, restarting and reconfiguring to a person.
  not_called 'az webapp stop'
  not_called 'az webapp restart'
  not_called 'az webapp config set'
}
fail() { printf 'FAILED: %s: %s\n' "$NAME" "$1"; FAILED=1; }
called() { grep -qF -- "$1" "$WORK/calls" || fail "expected a call to: $1"; }
not_called() { if grep -qF -- "$1" "$WORK/calls"; then fail "unexpected call to: $1"; fi; }

run 'new build healthy' 0 'Healthy' "$HEALTHY"
called '--track-status false'
if [[ ! "$(<"$WORK/id")" =~ ^[0-9A-Za-z.-]+$ ]]; then fail "unusable build id $(<"$WORK/id")"; fi
FIRST_ID="$(<"$WORK/id")"
# The runtime is read before anything is replaced, and the app is started before it is asked.
ORDER="$(grep -oE '^(az webapp (config show|deploy|start)|curl)' "$WORK/calls" | uniq | tr '\n' ',')"
if [[ "$ORDER" != 'az webapp config show,az webapp deploy,az webapp start,curl,' ]]; then fail "wrong order: $ORDER"; fi

run 'old build answers first' 0 'Healthy' "$OLD" "$HEALTHY"
if [[ "$(<"$WORK/id")" == "$FIRST_ID" ]]; then fail 'two runs used the same build id'; fi

run 'old build for ever' 2 'do not stop or restart' "$OLD"
run 'new build unhealthy' 1 'az webapp stop --name test-app' "$UNHEALTHY"
run "Azure's bodyless 503" 1 'could not start, or that it could not reach its database' "$AZURE_503"
START=refused run 'start refused, app healthy anyway' 0 'did not accept the request to start' "$HEALTHY"

RUNTIME='DOTNETCORE|10.0' run 'version mismatch' 1 'Nothing was deployed' "$HEALTHY"
not_called 'dotnet publish'
not_called 'az webapp deploy'

STAMP=lost run 'dll without the build id' 1 'does not carry build id' "$HEALTHY"
not_called 'az webapp deploy'

export SKIP_HEALTH=1
run 'health check skipped' 0 'Health not checked' "$AZURE_503"
called 'az webapp deploy'
not_called 'curl'
RUNTIME='DOTNETCORE|10.0' run 'version mismatch, health check skipped' 1 'Nothing was deployed' "$HEALTHY"
not_called 'az webapp deploy'

if [[ "$FAILED" -ne 0 ]]; then
  echo "::error::deploy-api-azure.sh does not behave as specified"
  exit 1
fi
echo "deploy-api-azure.sh: all cases passed"
