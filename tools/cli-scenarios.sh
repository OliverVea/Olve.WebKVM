#!/usr/bin/env bash
# The wkvm scenarios (src/cli/scenarios): installs wkvm from a running server, the way a user and a
# pipeline step get it, and runs every scenario with that binary against that server, as a machine
# token. beta-test runs it against beta, tools/api-image.sh against the local image; by hand:
#   WKVM_TOKEN=olve-webkvm_… tools/cli-scenarios.sh http://localhost:5000
# Each scenario adds its own apitest- switch (an address that never resolves), machine and preset, and removes them
# at the end. WKVM_SCENARIO_MAY_PRESS=1 only where the server drives no hardware (InMemory): never on a deployment.
set -euo pipefail
cd "$(dirname "$0")/.."
url="${1:?usage: tools/cli-scenarios.sh <server url>}"
: "${WKVM_TOKEN:?WKVM_TOKEN must be a machine token (olve-webkvm_…) the server accepts}"

bin=$(mktemp -d)
trap 'rm -rf "$bin"' EXIT
curl -fsSL "$url/install.sh" | WKVM_BASE_URL="$url" WKVM_INSTALL_DIR="$bin" sh

cd src/cli
[[ -d node_modules ]] || bun install --frozen-lockfile
WKVM_BIN="$bin/wkvm" WKVM_SCENARIO_URL="$url" bun test ./scenarios
