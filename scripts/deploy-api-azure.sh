#!/usr/bin/env bash
#
# deploy-api-azure.sh — publish the WebApi and deploy ONLY that to Azure App Service.
#
# Exists because the obvious commands are the dangerous ones. `az webapp up`, or a zip taken from
# the repository root, push the whole tree into wwwroot: .cs sources, .env, .git history,
# node_modules — all served over HTTP. This script publishes to a scratch directory, refuses to
# continue if anything that should never ship is in there, and deploys the verified archive.
#
# Usage:
#   APP=<webapp-name> RG=<resource-group> ./scripts/deploy-api-azure.sh
#   APP=... RG=... SKIP_HEALTH=1 ./scripts/deploy-api-azure.sh    # don't start it or poll /health afterwards
#
# Exit codes: 0 the new build is healthy (or was not checked), 2 an earlier build is still up and
# healthy, anything else a failure.
#
set -euo pipefail

APP="${APP:?set APP to the web app name}"
RG="${RG:?set RG to the resource group}"
PROJECT="${PROJECT:-src/WidgetWorks.WebApi/WidgetWorks.WebApi.csproj}"

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

STAGE="$(mktemp -d)"
ZIP="$(mktemp -u).zip"
cleanup() { rm -rf "$STAGE" "$ZIP"; }
trap cleanup EXIT

log() { printf '\n\033[1;34m==>\033[0m %s\n' "$*"; }
ok()  { printf '\033[1;32m  ✓\033[0m %s\n' "$*"; }
die() { printf '\033[1;31m  ✗ %s\033[0m\n' "$*" >&2; exit 1; }

# Names this one deployment, so that /health can say which build is answering. The time and process
# id are in it because the same commit, or a tree with uncommitted changes, can be deployed twice.
# Outside a git checkout there is no commit to name; the rest is still unique, so carry on.
COMMIT="$(git describe --always --dirty --abbrev=12 --exclude='*' 2>/dev/null || echo unknown)"
BUILD_ID="$COMMIT.manual.$(date -u +%Y%m%dT%H%M%SZ).$$"

# ---- 0. The web app must supply the .NET version the app targets --------------
# First, because nothing has been replaced yet: the version already running stays up.
log "Checking the .NET version $APP runs"
TARGET="$(dotnet msbuild "$PROJECT" -getProperty:TargetFramework)"
RUNTIME="$(az webapp config show --name "$APP" --resource-group "$RG" --query linuxFxVersion --output tsv)"
bash scripts/check-runtime-match.sh "$TARGET" "$RUNTIME" || die "Nothing was deployed."

# ---- 1. Publish to a scratch directory, never into the repo -------------------
log "Publishing $PROJECT as build $BUILD_ID"
dotnet publish "$PROJECT" -c Release -o "$STAGE" -p:SourceRevisionId="$BUILD_ID" --nologo -v q
ok "Published to a temporary directory"

# ---- 2. Refuse to ship anything that should never be public ------------------
# The check is on the staged output, so it catches a mis-typed -o as well as a bad zip root.
log "Auditing the publish output"
FORBIDDEN=0
while IFS= read -r found; do
  printf '\033[1;31m  ✗ %s\033[0m\n' "$found"
  FORBIDDEN=1
done < <(find "$STAGE" \
  \( -name '*.cs' -o -name '*.csproj' -o -name '.env' -o -name '.env.*' \
     -o -name '*.sln' -o -name '*.slnx' -o -name 'docker-compose*.yml' \) -print 2>/dev/null)

for dir in .git node_modules src web tests docs; do
  [[ -e "$STAGE/$dir" ]] && { printf '\033[1;31m  ✗ %s/ present\033[0m\n' "$dir"; FORBIDDEN=1; }
done

[[ "$FORBIDDEN" -eq 1 ]] && die "Publish output contains files that must not be deployed. Aborting."

[[ -f "$STAGE/WidgetWorks.WebApi.dll" ]] || die "WidgetWorks.WebApi.dll missing — publish did not produce a runnable app."
[[ -f "$STAGE/appsettings.json" ]]       || die "appsettings.json missing — the app needs its non-secret defaults."
# Without its name in the dll, the new build could never be recognised after the deploy.
grep -qF "$BUILD_ID" "$STAGE/WidgetWorks.WebApi.dll" || die "WidgetWorks.WebApi.dll does not carry build id $BUILD_ID."
ok "Only build output present ($(find "$STAGE" -type f | wc -l | tr -d ' ') files)"

# ---- 3. Zip the CONTENTS, not the folder -------------------------------------
# A zip of the folder itself nests everything one level down and App Service serves nothing.
log "Packaging"
(cd "$STAGE" && zip -qr "$ZIP" .)
ok "Archive built"

# ---- 4. Deploy ---------------------------------------------------------------
# az would also wait for the app to start, and end this script here if it did not. Step 5 makes
# that decision and says what to do, so az only has to report that the files are in place.
log "Deploying to $APP"
az webapp deploy --name "$APP" --resource-group "$RG" --type zip --src-path "$ZIP" --track-status false --output none
ok "Deployed build $BUILD_ID"

# ---- 5. Confirm that the new build came up -----------------------------------
# Azure lets the old process answer until the new one is up, so only an answer that names the build
# published above counts. This script never stops the app; it says when that is worth doing.
if [[ "${SKIP_HEALTH:-0}" == "1" ]]; then
  ok "Health not checked. The new build is up when /health shows \"build\":\"$BUILD_ID\""
  exit 0
fi

HOST="$(az webapp show --name "$APP" --resource-group "$RG" --query defaultHostName -o tsv)"
log "Starting $APP and waiting for the new build on https://$HOST/health"
# A stopped app answers 403 for ever, so start it. A failed start is only reported, because the
# health check decides.
az webapp start --name "$APP" --resource-group "$RG" --output none \
  || printf '  Azure did not accept the request to start the app; checking its health anyway.\n'

LOG_HINT="    The log stays empty until logging is turned on: see 'Turning the application log on' in docs/handbook/09-runbook.md."
RESULT=0
bash scripts/wait-for-build.sh "https://$HOST/health" "$BUILD_ID" || RESULT=$?
case "$RESULT" in
  0) ok "Healthy" ;;
  2) echo "    The site still works, so do not stop or restart the app. See why the new build is not up:"
     echo "      az webapp log tail --name $APP --resource-group $RG"
     echo "$LOG_HINT" ;;
  *) echo "    The app is still running and may be using up the CPU quota. See why it is not healthy:"
     echo "      az webapp log tail --name $APP --resource-group $RG"
     echo "$LOG_HINT"
     echo "    To stop it while you investigate:"
     echo "      az webapp stop --name $APP --resource-group $RG"
     echo "    After fixing the code or a setting, run this script again. It also starts a stopped app." ;;
esac
exit "$RESULT"
