#!/usr/bin/env bash
# Tests the project's own rules in .gitleaks.toml with invented values, in a temporary folder.
# secret-scan.yml runs this before the real scan: a rule that no longer matches anything looks
# exactly like a clean repository.
#
#   ./scripts/test-gitleaks-rules.sh        # uses the gitleaks on PATH

set -euo pipefail

CONFIG="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/.gitleaks.toml"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FAILED=0
CASE=0

# Put together here, so that no line of this file looks like a credential to the real scan.
PG=postgresql
KEY=Password
INVENTED="Kq7vZ2mT9x""Rb4LwN"
URL="$PG://app_owner:$INVENTED@ep-sample-1.us-east-2.aws.neon.tech/shop?sslmode=require"
PAIRS="Host=ep-sample-1.us-east-2.aws.neon.tech;Database=shop;Username=app_owner;$KEY=$INVENTED;SSL Mode=VerifyFull"

# scan <file> <line>: prints the ids of the rules that fire, or "none".
scan() {
  local dir="$WORK/$((CASE += 1))" out code=0
  mkdir -p "$dir/$(dirname "$1")"
  printf '%s\n' "$2" > "$dir/$1"
  # 9, because gitleaks uses 1 for its own errors too, and an error must not pass for a finding.
  out="$(gitleaks detect --no-git --source "$dir" --config "$CONFIG" --redact --no-banner --no-color \
    --verbose --exit-code 9 2>&1)" || code=$?
  case "$code" in
    0) FOUND=none ;;
    9) FOUND="$(sed -n 's/^RuleID: *//p' <<< "$out" | sort -u | tr '\n' ' ')" ;;
    *) printf 'gitleaks failed with exit code %s: %s\n' "$code" "$out"; exit 1 ;;
  esac
  if [[ "$out" == *"$INVENTED"* ]]; then
    echo "FAILED: $1: --redact printed the value"
    FAILED=1
  fi
}

# caught <rule> <file> <line>
caught() {
  scan "$2" "$3"
  if [[ " $FOUND" != *" $1 "* ]]; then
    printf 'FAILED: %s: wanted %s, got %s\n' "$2" "$1" "$FOUND"
    FAILED=1
  fi
}

# allowed <file> <line>
allowed() {
  scan "$1" "$2"
  if [[ "$FOUND" != none ]]; then
    printf 'FAILED: %s: %s should have been allowed, got %s\n' "$1" "$2" "$FOUND"
    FAILED=1
  fi
}

# Both forms, in code and in every file that used to be exempt.
for file in src/Notes.cs README.md web/README.md docs/handbook/10-deploy-azure-free.md .env.example \
            scripts/smoke-test.ps1 src/WidgetWorks.Infrastructure/Migrations/0002_seed.sql; do
  caught widgetworks-pg-url "$file" "$URL"
  caught widgetworks-pg-connection-string "$file" "$PAIRS"
done

caught widgetworks-pg-url a.txt "postgres://app_owner:$INVENTED@db.neon.tech/shop"
caught widgetworks-pg-url a.txt "POSTGRESQL://app_owner:$INVENTED@db.neon.tech/shop"
caught widgetworks-pg-url a.txt "$PG+asyncpg://app_owner:$INVENTED@db.neon.tech/shop"
caught widgetworks-pg-url a.txt "$PG://:$INVENTED@db.neon.tech/shop"
# A placeholder word beside the password does not excuse the password.
caught widgetworks-pg-url a.txt "$PG://app_owner:$INVENTED@db.example.test/shop"
caught widgetworks-pg-url a.txt "$PG://app_owner:password$INVENTED@db.neon.tech/shop"
caught widgetworks-pg-connection-string a.txt "Host=db.example.test;$KEY=$INVENTED"
# Npgsql accepts three names for the password, in any case, order and quotes, with spaces around "=".
for key in Password Pwd PSW; do
  for line in "Host=db.neon.tech;Username=app_owner;$key=$INVENTED" \
              "$key=$INVENTED;Username=app_owner;Host=db.neon.tech" \
              "$key=$INVENTED;Server=db.neon.tech" \
              "Host = db.neon.tech ; $key = $INVENTED" \
              "$key = $INVENTED ; Host = db.neon.tech" \
              "Host=db.neon.tech;$key='$INVENTED'" \
              "Host=db.neon.tech;$key=\"two words; $INVENTED\"" \
              "$key = 'two words; $INVENTED' ; Host = db.neon.tech"; do
    caught widgetworks-pg-connection-string a.txt "$line"
  done
  for line in "Host=<host>.neon.tech;Username=<user>;$key=<pw>" \
              "$key = '<pw>' ; Host = <host>.neon.tech" \
              "Host=db.neon.tech;$key=..." \
              "$key = '...' ; Host = db.neon.tech" \
              "$key = replace-me-locally ; Host = localhost"; do
    allowed docs/a.md "$line"
  done
done

# The other project rules that hold a value beside a name. scan also checks that it stays redacted.
caught widgetworks-stripe-live-key a.txt "key: sk_live""_$INVENTED"
caught widgetworks-smtp-or-email-key a.txt "SMTP_PASSWORD""=$INVENTED"
caught widgetworks-jwt-signing-key a.json "{ \"JwtSigningKey\""": \"$INVENTED\" }"

# The placeholders the documentation uses.
allowed docs/a.md 'psql "postgresql://<user>:<pw>@<host>.neon.tech/widgetworks?sslmode=verify-full"'
allowed docs/a.md 'postgresql://user:password@host/db'
allowed docs/a.md 'postgresql://db.neon.tech/widgetworks'
allowed docs/a.md 'Host=<host>.neon.tech;Database=widgetworks;Username=<user>;Password=<pw>;SSL Mode=VerifyFull'
allowed docs/a.md 'Host=localhost;Port=5432;Database=widgetworks;Username=widgetworks;Password=replace-me-locally'

if [[ "$FAILED" -ne 0 ]]; then
  echo "::error::.gitleaks.toml does not catch or allow what it should"
  exit 1
fi
echo ".gitleaks.toml: all $CASE cases passed"
