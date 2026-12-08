#!/bin/sh
# Installs reg from Olve.Regression and submits the screenshots as a pipeline run. --supersede cancels a run still
# waiting for review (an older build's, or this step's earlier attempt); run from visual-review's preflight.
# Regression posts the verdict to CALLBACK_URL.
set -e
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq --no-install-recommends ca-certificates curl >/dev/null

curl -fsSL "$REG_URL/install.sh" | REG_INSTALL_DIR=/work/bin sh
REG_API_URL="$REG_URL" /work/bin/reg submit "$REG_PROJECT" "$SCREENSHOTS"/*.png \
  --platform "$PLATFORM" --commit "$SHA" --pipeline --supersede \
  --source-url "$SOURCE_URL" --callback-url "$CALLBACK_URL" --json > "$OUT"
cat "$OUT"
