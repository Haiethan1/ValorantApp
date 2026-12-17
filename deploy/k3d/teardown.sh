#!/usr/bin/env bash
set -euo pipefail

export MSYS_NO_PATHCONV=1

k3d cluster delete shamebot-dev
