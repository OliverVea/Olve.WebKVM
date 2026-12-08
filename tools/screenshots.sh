#!/usr/bin/env bash
# Screenshots of the SPA for Olve.Regression (tools/screenshots/): builds the contract's client and the SPA, then
# shoots each view of tools/screenshots/views.ts on a desktop and a phone, light and dark, into <out> (default
# artifacts/screenshots) as <view>.<viewport>.<theme>.png.
#
#   tools/screenshots.sh [<out>]            here: needs bun and the Chromium of Playwright 1.65.1
#                                           (bunx playwright@1.65.1 install chromium)
#   tools/screenshots.sh --docker [<out>]   in the pipeline's image, so the pixels match the screenshots step's
#                                           (fonts and browser are the image's); needs Docker and bun
set -euo pipefail
cd "$(dirname "$0")/.."

# The screenshots step's image (.pipelines/steps.ts): the same Playwright as tools/screenshots/package.json.
image="mcr.microsoft.com/playwright:v1.65.1-noble"

if [[ "${1:-}" == "--docker" ]]; then
  out="${2:-artifacts/screenshots}"
  bun=$(command -v bun) || { echo "tools/screenshots.sh --docker needs bun on PATH" >&2; exit 1; }
  mkdir -p "$out"
  exec docker run --rm --init --ipc=host --user "$(id -u):$(id -g)" -e HOME=/tmp \
    -v "$PWD:/repo" -w /repo -v "$bun:/usr/local/bin/bun:ro" \
    "$image" tools/screenshots.sh "$out"
fi

out="${1:-artifacts/screenshots}"
deps() { [[ -d node_modules ]] || bun install --frozen-lockfile; }
(cd src/spec && deps && bun run build >/dev/null)
(cd src/frontend && deps && bun run build >/dev/null)
(cd tools/screenshots && deps >/dev/null)
mkdir -p "$out"
rm -f "$out"/*.png
bun tools/screenshots/shoot.ts src/frontend/dist "$out"
