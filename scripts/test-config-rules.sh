#!/usr/bin/env bash
# Checks rules that a one-line edit to a config file could undo without anything failing: which
# ports Docker opens, which user the containers run as, what triggers a production deploy, and that
# tools and packages come at a fixed version. Reads files only; builds and starts nothing.
#
#   ./scripts/test-config-rules.sh [folder to check]

set -euo pipefail

cd "${1:-$(dirname "${BASH_SOURCE[0]}")/..}"
FAILED=0
fail() { printf 'FAILED: %s\n' "$1"; FAILED=1; }
read_file() { tr -d '\r' < "$1"; }

# --- docker-compose.yml: every port is open to this computer only ---
# Asks Compose, so that any way of writing a port is understood. The values in .env.example fill in
# the variables the file insists on.
CONFIG="$(docker compose -f docker-compose.yml --env-file .env.example config)"
if grep -q 'network_mode: host' <<< "$CONFIG"; then fail 'docker-compose.yml: network_mode host opens every port'; fi
# Each port is a list item that starts with its mode. Prints the ones without a loopback address.
OPEN="$(awk '
  function check() { if (port != "" && address !~ /^(127\.0\.0\.1|::1)$/) print port " on " (address == "" ? "every address" : address); port = "" }
  /^ *- mode: / { check(); port = "?"; address = ""; seen++; next }
  port != "" && / host_ip: / { address = $2; gsub(/"/, "", address) }
  port != "" && / published: / { port = $2 }
  /^    [a-z]/ { check() }
  END { check(); if (!seen) print "no published port found, so nothing was checked" }' <<< "$CONFIG")"
if [[ -n "$OPEN" ]]; then fail "docker-compose.yml: a port is not limited to 127.0.0.1 or ::1: $OPEN"; fi

# --- Dockerfiles: the final image names a user, and it is not root ---
for file in Dockerfile.api Dockerfile.web; do
  user="$(read_file "$file" | awk 'toupper($1) == "FROM" { user = "" } toupper($1) == "USER" { user = $2 } END { print user }')"
  if [[ -z "$user" || "$user" =~ ^(root|0)(:|$) ]]; then fail "$file: the final image runs as root"; fi
done

# --- The deploy workflows start only for files that ship ---
# paths <workflow>: the entries under push > paths, in order.
paths() {
  read_file ".github/workflows/$1" |
    awk '/^    paths:$/ { on = 1; next } on && !/^      / { exit } on' | sed -n "s/^ *- '\(.*\)'$/\1/p"
}

# deploys <workflow> <file>: GitHub's rule, where the last entry that matches decides.
deploys() {
  local entry glob result=1
  while IFS= read -r entry; do
    glob="${entry#!}"
    # ** crosses folders and may also stand for no folder at all, as in web/**/*.md for web/a.md.
    glob="${glob//'**/'/'*'}"
    glob="${glob//'**'/'*'}"
    # Unquoted on purpose: the right-hand side is a pattern.
    if [[ "$2" == $glob ]]; then
      if [[ "$entry" == '!'* ]]; then result=1; else result=0; fi
    fi
  done < <(paths "$1")
  return "$result"
}
starts() { deploys "$1" "$2" || fail "$1 does not deploy a change to $2, which ships"; }
ignores() { if deploys "$1" "$2"; then fail "$1 deploys a change to $2, which does not ship"; fi; }

for file in src/WidgetWorks.WebApi/Program.cs src/WidgetWorks.WebApi/appsettings.json \
            src/WidgetWorks.Infrastructure/Migrations/0001_init.sql Directory.Build.props global.json; do
  starts deploy-api.yml "$file"
  ignores deploy-web.yml "$file"
done
for file in web/src/App.tsx web/src/pages/HomePage.tsx web/public/staticwebapp.config.json web/index.html \
            web/package.json web/package-lock.json web/vite.config.ts web/tsconfig.json; do
  starts deploy-web.yml "$file"
  ignores deploy-api.yml "$file"
done
for file in README.md docs/handbook/README.md src/README.md src/WidgetWorks.WebApi/NOTES.md web/README.md web/src/pages/NOTES.md \
            Dockerfile.api Dockerfile.web docker-compose.yml web/nginx.conf WidgetWorks.slnx coverlet.runsettings \
            tests/WidgetWorks.UnitTests/A.cs web/src/App.test.tsx web/src/lib/money.test.ts web/src/test/setup.ts \
            web/vitest.config.ts web/.dependency-cruiser.cjs web/.env.example web/.gitignore \
            scripts/smoke-test.ps1 .github/workflows/test-suite.yml .github/workflows/ci.yml; do
  ignores deploy-api.yml "$file"
  ignores deploy-web.yml "$file"
done

# --- Tools and packages come at a fixed version ---
# "npm install" takes whatever is newest within a range. "npm ci" takes what the lock file says.
while IFS= read -r line; do
  fail "npm install instead of npm ci: $line"
done < <(grep -nE '\bnpm\b.*\b(install|i|add)\b' Dockerfile.api Dockerfile.web infra/*.ps1 .github/workflows/*.yml |
  grep -vE '^[^:]+:[0-9]+: *#' || true)

# npx --yes runs the newest version unasked, here on a computer signed in to Azure or Neon.
while IFS= read -r line; do
  fail "npx without an exact version: $line"
done < <(grep -rnE '\bnpx +(--yes|-y)\b|\bnpx +(neonctl|@azure/)' README.md docs infra .github/workflows |
  grep -vE "\bnpx +(--yes +|-y +)?['\"]?@?[a-z0-9/-]+@[0-9]+\.[0-9]+\.[0-9]+['\"]?( |\`|$|.\$)" || true)

# Other programs on the computer can read a command line, so a token does not belong on one.
while IFS= read -r line; do
  fail "deployment token on the command line: $line"
done < <(grep -rnE -e '--deployment-token' README.md docs infra .github/workflows || true)

if [[ "$FAILED" -ne 0 ]]; then
  echo "::error::A configuration file breaks a rule in scripts/test-config-rules.sh"
  exit 1
fi
echo "Configuration rules: all checks passed"
