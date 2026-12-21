#!/usr/bin/env bash
# Setup script for the Claude Code cloud environment ("valorantapp-ci"). Pasted into the environment's
# setup field at claude.ai/code; kept here so it is reviewed like code. See docs/plans/cloud-steering.md.
# Runs as root on Ubuntu 24.04 before Claude starts. Must exit 0 and finish in a few minutes so it can be cached.
# No secrets are needed or wanted: the test suite is hermetic. Never add tokens or App.config values here.
set -euo pipefail

export DEBIAN_FRONTEND=noninteractive
export DOTNET_NOLOGO=1
export DOTNET_CLI_TELEMETRY_OPTOUT=1

# Ubuntu's own package, so this works with "Limited" network access (no download from dot.net).
if ! command -v dotnet >/dev/null 2>&1 || ! dotnet --list-sdks | grep -q '^10\.'; then
  apt-get update -y
  apt-get install -y --no-install-recommends dotnet-sdk-10.0
fi

# tools/agent/verify.py and the guard are Python 3 stdlib only.
python3 --version

# Warm the NuGet cache. Never fail the whole setup if a package source is unreachable.
if [ -f ValorantApp.sln ]; then
  dotnet restore ValorantApp.sln || echo "warning: dotnet restore failed during setup; the session will retry"
fi

dotnet --info | head -n 5
