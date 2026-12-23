#!/usr/bin/env bash
# Fails when the app targets a different .NET version from the one the web app is set to run.
#
# The publish is framework-dependent, so the web app has to supply the runtime. Deploying a
# net11.0 build to a web app still set to .NET 10 gives an app that cannot start. That happened
# on 2026-11-23, when a dependency update moved the target framework and nothing moved Azure.
#
#   ./scripts/check-runtime-match.sh <TargetFramework> <linuxFxVersion>
#   ./scripts/check-runtime-match.sh net11.0 'dotnet|11'
#
# It only compares. Changing the web app's runtime is left to a person.

set -euo pipefail

TARGET_FRAMEWORK="${1-}"
LINUX_FX_VERSION="${2-}"

# A rejected value is printed with %q, which keeps it on one line. Printed raw, a line break in it
# could start a line of its own that GitHub reads as a workflow command.
if [[ ! "$TARGET_FRAMEWORK" =~ ^net([0-9]+)\.([0-9]+)$ ]]; then
  printf "::error::Cannot read a .NET version from the app's target framework %q (expected something like net11.0).\n" "$TARGET_FRAMEWORK"
  exit 1
fi
APP_VERSION="${BASH_REMATCH[1]}.${BASH_REMATCH[2]}"

# Azure has used two spellings: 'DOTNETCORE|10.0' up to .NET 10, and 'dotnet|11' from .NET 11.
if [[ ! "$LINUX_FX_VERSION" =~ ^(DOTNETCORE|dotnet)\|([0-9]+)(\.([0-9]+))?$ ]]; then
  printf "::error::Cannot read a .NET version from the web app's linuxFxVersion %q (expected something like dotnet|11 or DOTNETCORE|10.0).\n" "$LINUX_FX_VERSION"
  exit 1
fi
AZURE_VERSION="${BASH_REMATCH[2]}.${BASH_REMATCH[4]:-0}"

if [[ "$APP_VERSION" != "$AZURE_VERSION" ]]; then
  echo "::error::.NET version mismatch: the app targets .NET $APP_VERSION ($TARGET_FRAMEWORK) but the web app runs .NET $AZURE_VERSION ($LINUX_FX_VERSION). The app would not start. Set the web app's runtime stack to .NET $APP_VERSION, then run this again. 'az webapp list-runtimes --os linux' lists the names Azure accepts."
  exit 1
fi

echo "Runtime matches: the app targets $TARGET_FRAMEWORK and the web app runs $LINUX_FX_VERSION"
