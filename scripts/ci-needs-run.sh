#!/usr/bin/env bash
# Decides whether a pull request changed anything outside a workflow's ignored paths.
#
# A required check has to report on every pull request, so the workflow cannot use paths-ignore.
# It starts every time, asks this script, and skips its expensive steps on run=false.
#
#   EVENT_NAME=pull_request BASE_SHA=<sha> ./scripts/ci-needs-run.sh '**.md' 'docs/**' LICENSE
#
# Prints run=true or run=false on stdout and the reason on stderr. run=false needs proof: when the
# changed files cannot be listed, the answer is run=true.

set -euo pipefail

EVENT_NAME="${EVENT_NAME-}"
BASE_SHA="${BASE_SHA-}"

if [[ $# -eq 0 ]]; then
  echo "::error::ci-needs-run.sh was given no ignored paths." >&2
  exit 1
fi

# Only names and ** are understood. In [[ ]] a single * also crosses folders, which it does not in
# a workflow filter, so it would ignore more than it says. Refuse it rather than skip by mistake.
GLOBS=()
for pattern in "$@"; do
  if [[ ! "${pattern//'**'/}" =~ ^[A-Za-z0-9._/-]*$ ]]; then
    printf '::error::ci-needs-run.sh cannot read the ignored path %q. Use plain names and ** only.\n' "$pattern" >&2
    exit 1
  fi
  GLOBS+=("${pattern//'**'/'*'}")
done

run() {
  echo "$2" >&2
  echo "run=$1"
  exit 0
}

if [[ "$EVENT_NAME" != pull_request ]]; then
  run true "Not a pull request: running everything."
fi

if [[ ! "$BASE_SHA" =~ ^[0-9a-f]{40,64}$ ]]; then
  run true "::warning::The pull request's base commit is missing or unreadable: running everything."
fi

# --no-renames lists both ends of a move. Without it a file moved from src/ to docs/ shows only
# its docs/ name. -z keeps odd file names whole. A file, not a pipe, so a git failure is seen.
LIST="$(mktemp)"
trap 'rm -f "$LIST"' EXIT
if ! git diff --name-only --no-renames -z "$BASE_SHA...HEAD" -- > "$LIST"; then
  run true "::warning::Could not list the pull request's changed files: running everything."
fi

COUNT=0
while IFS= read -r -d '' file; do
  COUNT=$((COUNT + 1))
  ignored=false
  for glob in "${GLOBS[@]}"; do
    # Unquoted on purpose: the right-hand side is a pattern.
    if [[ "$file" == $glob ]]; then
      ignored=true
      break
    fi
  done
  if [[ "$ignored" == false ]]; then
    # %q keeps the name on one line, so it cannot start a workflow command of its own.
    run true "$(printf 'Running everything: %q changed.' "$file")"
  fi
done < "$LIST"

if [[ "$COUNT" -eq 0 ]]; then
  run true "The pull request lists no changed files: running everything."
fi

run false "::notice::All $COUNT changed files are on this workflow's ignore list, so its build and test steps were skipped."
