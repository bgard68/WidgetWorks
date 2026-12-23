#!/usr/bin/env bash
# Tests which Dependabot updates dependabot-auto-merge.yml lets merge by themselves. It runs the
# "decide" step's own script, taken out of the workflow, so there is no second copy to drift.
#
#   ./scripts/test-dependabot-auto-merge.sh

set -euo pipefail

WORKFLOW="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/../.github/workflows/dependabot-auto-merge.yml"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FAILED=0

# The lines of the block under "run: |", after "id: decide".
tr -d '\r' < "$WORKFLOW" | awk '
  /^        id: decide$/ { step = 1 }
  step && /^        run: \|$/ { on = 1; next }
  on && !/^          / { exit }
  on { print substr($0, 11) }' > "$WORK/decide.sh"
if [[ ! -s "$WORK/decide.sh" ]]; then
  echo "::error::No decide step found in dependabot-auto-merge.yml"
  exit 1
fi

# The merge must depend on that answer, and on the answer being exactly true.
GUARD="$(tr -d '\r' < "$WORKFLOW" | awk '
  /^      - / { condition = "none" }
  /^        if: / { condition = $0 }
  /gh pr merge/ && !/^ *#/ { print condition }')"
if [[ "$GUARD" != "        if: steps.decide.outputs.allowed == 'true'" ]]; then
  echo "FAILED: the merge step does not wait for allowed == 'true'"
  FAILED=1
fi

MINOR=version-update:semver-minor
PATCH=version-update:semver-patch
MAJOR=version-update:semver-major

# expect <true|false> <ecosystem> <update types, comma separated>
expect() {
  : > "$WORK/output"
  GITHUB_OUTPUT="$WORK/output" ECOSYSTEM="$2" UPDATE_TYPES="$3" bash -e "$WORK/decide.sh" > /dev/null
  if [[ "$(<"$WORK/output")" != "allowed=$1" ]]; then
    printf 'FAILED: %q with %q: wanted allowed=%s, got %q\n' "$2" "$3" "$1" "$(<"$WORK/output")"
    FAILED=1
  fi
}

# The spellings are the ones the action printed in past runs of the workflow.
expect true nuget "$MINOR"
expect true npm_and_yarn "$PATCH"
expect true docker "$PATCH"
expect true npm_and_yarn "$MINOR,$PATCH,$PATCH"

expect false github_actions "$PATCH"
expect false github_actions "$MINOR"
expect false github-actions "$PATCH"

expect false nuget "$MAJOR"
expect false nuget "$PATCH,$MAJOR"

# Not known: nothing at all, one of several, a word that is new, and a null written out.
expect false nuget ''
expect false npm_and_yarn "$MINOR,"
expect false npm_and_yarn ",$MINOR"
expect false npm_and_yarn "$MINOR,,$PATCH"
expect false nuget version-update:semver-prerelease
expect false nuget null
expect false '' "$PATCH"
expect false pip "$PATCH"
expect false $'nuget\ngithub_actions' "$PATCH"

if [[ "$FAILED" -ne 0 ]]; then
  echo "::error::dependabot-auto-merge.yml would merge something it should leave for a person"
  exit 1
fi
echo "dependabot-auto-merge.yml: all cases passed"
