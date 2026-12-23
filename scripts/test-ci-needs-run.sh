#!/usr/bin/env bash
# Tests ci-needs-run.sh against real, temporary git repositories, using the ignore lists the
# workflows really pass. ci.yml and smoke-test.yml run this just before relying on the answer:
# ci.yml ignores scripts/**, so without it a broken script could switch the checks off unnoticed.
#
#   ./scripts/test-ci-needs-run.sh

set -euo pipefail

SCRIPTS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="$SCRIPTS/ci-needs-run.sh"
WORKFLOWS="$SCRIPTS/../.github/workflows"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FAILED=0

# The machine's own git settings must not change the result.
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
export GIT_AUTHOR_NAME=test GIT_AUTHOR_EMAIL=test@example.test
export GIT_COMMITTER_NAME=test GIT_COMMITTER_EMAIL=test@example.test

fail() {
  printf 'FAILED: %s\n' "$1"
  FAILED=1
}

# --- The workflows' own lists ---

# trigger <workflow> <push|pull_request>: the lines under that trigger.
trigger() {
  tr -d '\r' < "$WORKFLOWS/$1" |
    awk -v key="  $2:" '$0 == key { on = 1; next } /^ ? ?[^ #]/ { on = 0 } on'
}

# The paths handed to ci-needs-run.sh, one per line.
step_paths() {
  tr -d '\r' < "$WORKFLOWS/$1" |
    sed -n "s/^ *bash scripts\/ci-needs-run\.sh \(.*\) >> .*/\1/p" | tr -d "'" | tr ' ' '\n'
}

for workflow in ci.yml smoke-test.yml; do
  if trigger "$workflow" pull_request | grep -q '^ *paths'; then
    fail "$workflow filters pull requests by path, so its required check would never report"
  fi
  push="$(trigger "$workflow" push | sed -n "s/^ *- '\(.*\)'$/\1/p")"
  if [[ -z "$push" || "$push" != "$(step_paths "$workflow")" ]]; then
    fail "$workflow ignores different paths on push and on pull requests"
  fi
done

mapfile -t CI < <(step_paths ci.yml)
mapfile -t SMOKE < <(step_paths smoke-test.yml)

# --- The decision ---

# expect <name> <true|false> <base commit> <ignored path>...   Judges the repository's HEAD.
EVENT=pull_request
expect() {
  local name="$1" want="$2" base="$3" out
  shift 3
  out="$(EVENT_NAME="$EVENT" BASE_SHA="$base" bash "$SCRIPT" "$@" 2> "$WORK/reason")" || out="exit $?"
  if [[ "$out" != "run=$want" ]]; then
    fail "$(printf '%s: wanted run=%s, got %q (%q)' "$name" "$want" "$out" "$(<"$WORK/reason")")"
  fi
  if grep -q '^::warning::forged' "$WORK/reason"; then
    fail "$name: a file name forged a workflow command"
  fi
}

git init -q "$WORK/repo"
cd "$WORK/repo"
mkdir -p src docs scripts
echo 'class A {}' > src/A.cs
echo 'guide' > docs/guide.md
echo 'echo hi' > scripts/x.sh
echo 'readme' > README.md
git add . && git commit -q -m base
BASE="$(git rev-parse HEAD)"

# change <command>: starts again from the base commit, runs the command and commits the result.
change() {
  git checkout -q --detach "$BASE"
  eval "$1"
  git add -A
  git commit -q --allow-empty -m change
}

change 'echo more >> docs/guide.md; echo more >> README.md; echo x > .gitignore; echo x > LICENSE; echo x > src/notes.md'
expect 'docs only (ci)' false "$BASE" "${CI[@]}"
expect 'docs only (smoke)' false "$BASE" "${SMOKE[@]}"
DOCS_ONLY="$(git rev-parse HEAD)"

change 'echo more >> docs/guide.md; echo x > docs/übersicht.md'
expect 'a docs name that git would quote' false "$BASE" "${CI[@]}"

change 'echo more >> src/A.cs'
expect 'code only (ci)' true "$BASE" "${CI[@]}"
expect 'code only (smoke)' true "$BASE" "${SMOKE[@]}"

change 'echo more >> docs/guide.md; echo more >> README.md; echo more >> src/A.cs'
expect 'docs and code' true "$BASE" "${CI[@]}"

change 'echo more >> scripts/x.sh'
expect 'scripts only (ci ignores them)' false "$BASE" "${CI[@]}"
expect 'scripts only (smoke does not)' true "$BASE" "${SMOKE[@]}"

change 'git mv docs/guide.md src/guide.txt'
expect 'moved from docs to src' true "$BASE" "${CI[@]}"
change 'git mv src/A.cs docs/A.cs'
expect 'moved from src to docs' true "$BASE" "${CI[@]}"
change 'git rm -q src/A.cs'
expect 'code deleted' true "$BASE" "${CI[@]}"

change 'mkdir docsite; echo x > docsite/a.cs'
expect 'a folder that only starts like docs' true "$BASE" "${CI[@]}"
change 'echo x > src/LICENSE'
expect 'LICENSE outside the root' true "$BASE" "${CI[@]}"
change 'echo x > a.md.cs'
expect 'a name that only contains .md' true "$BASE" "${CI[@]}"
change ':'
expect 'no changed files' true "$BASE" "${CI[@]}"

# A file name with a line break. Made from git objects, because Windows cannot hold such a file.
# It starts with "a" to be the first change that is not ignored, which is the one printed.
blob="$(git rev-parse "$BASE:src/A.cs")"
tree="$(printf '100644 blob %s\t%s\0' "$blob" $'a\n::warning::forged' | git mktree -z)"
git update-ref --no-deref HEAD "$(git commit-tree "$tree" -p "$BASE" -m odd)"
expect 'a file name with a line break' true "$BASE" "${CI[@]}"
git reset -q --hard "$BASE"

# What GitHub checks out: the pull request merged into a main that has moved on.
change 'echo more >> src/A.cs'
MAIN="$(git rev-parse HEAD)"
git merge -q --no-edit "$DOCS_ONLY" > /dev/null
expect 'docs only, after main gained code' false "$MAIN" "${CI[@]}"
expect 'the same with an out-of-date base' true "$BASE" "${CI[@]}"

# Whatever stops the comparison must not skip anything. HEAD is a docs-only change here.
git checkout -q --detach "$DOCS_ONLY"
expect 'the branch itself, without the merge' false "$MAIN" "${CI[@]}"
expect 'base commit not in the clone' true 1111111111111111111111111111111111111111 "${CI[@]}"
expect 'no base commit' true '' "${CI[@]}"
expect 'a base that is not a commit id' true "--output=$WORK/oops" "${CI[@]}"
if compgen -G "$WORK/oops*" > /dev/null; then
  fail 'a base that is not a commit id was read as a git option'
fi
unrelated="$(git commit-tree "$(git mktree < /dev/null)" -m unrelated)"
expect 'no shared history' true "$unrelated" "${CI[@]}"
git -c advice.detachedHead=false clone -q --depth 1 "file://$WORK/repo" "$WORK/shallow"
cd "$WORK/shallow"
expect 'shallow clone' true "$BASE" "${CI[@]}"
mkdir "$WORK/empty"
cd "$WORK/empty"
expect 'not a git repository' true "$BASE" "${CI[@]}"
cd "$WORK/repo"

for EVENT in push workflow_dispatch ''; do
  expect "event '$EVENT'" true "$BASE" "${CI[@]}"
done
EVENT=pull_request

# refuse <name> <ignored path>...   A list the script cannot read stops the job.
refuse() {
  local name="$1" out
  shift
  if out="$(EVENT_NAME=pull_request BASE_SHA="$BASE" bash "$SCRIPT" "$@" 2> /dev/null)" || [[ -n "$out" ]]; then
    fail "$name: should have been refused, got $out"
  fi
}
refuse 'no ignored paths'
refuse 'a single *' 'docs/*'
refuse 'an exception' '**.md' '!README.md'

if [[ "$FAILED" -ne 0 ]]; then
  echo "::error::ci-needs-run.sh does not behave as specified"
  exit 1
fi
echo "ci-needs-run.sh: all cases passed"
