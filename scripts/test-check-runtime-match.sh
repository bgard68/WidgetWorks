#!/usr/bin/env bash
# Tests check-runtime-match.sh. The deploy workflow runs this just before relying on the check.
#
#   ./scripts/test-check-runtime-match.sh

set -euo pipefail

CHECK="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/check-runtime-match.sh"
FAILED=0

# expect <pass|fail> <TargetFramework> <linuxFxVersion> [text the output must contain]
expect() {
  local want="$1" tfm="$2" fx="$3" text="${4-}" got=pass out
  out="$(bash "$CHECK" "$tfm" "$fx" 2>&1)" || got=fail
  # Every result is exactly one line, so a hostile value cannot add a line of its own.
  if [[ "$got" != "$want" || "$out" == *$'\n'* || "$out" != *"$text"* ]]; then
    printf 'FAILED: %q vs %q: wanted %s, got %s: %q\n' "$tfm" "$fx" "$want" "$got" "$out"
    FAILED=1
  fi
}

expect pass net11.0 'dotnet|11'
expect pass net11.0 'dotnet|11.0'
expect pass net10.0 'DOTNETCORE|10.0'

# The 2026-11-23 outage. The message has to name both versions.
expect fail net11.0 'DOTNETCORE|10.0' 'targets .NET 11.0 (net11.0) but the web app runs .NET 10.0 (DOTNETCORE|10.0)'
expect fail net10.0 'dotnet|11'
expect fail net11.0 'dotnet|1'

# Anything unreadable fails rather than passing by accident.
expect fail net11.0 ''
expect fail '' 'dotnet|11'
expect fail net11.0 'NODE|22-lts'
expect fail net11.0 $'dotnet|11\n::warning::forged'
expect fail $'net11.0\n::warning::forged' 'dotnet|11'

if [[ "$FAILED" -ne 0 ]]; then
  echo "::error::check-runtime-match.sh does not behave as specified"
  exit 1
fi
echo "check-runtime-match.sh: all cases passed"
