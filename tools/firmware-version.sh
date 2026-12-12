#!/usr/bin/env bash
# The firmware's version: the xiao crate's version, plus the first 12 hex digits of a SHA-256 over everything that
# goes into the image (the two crates' code and locks, the toolchain pin, sdkconfig and partitions, the device
# contract, the spec compiler's lock and these build scripts) and over $FIRMWARE_RECIPE (the pipeline puts its
# builder image there). The same inputs give the same version, so a WebKVM-only change ships the same firmware and
# no device is updated; any change to the inputs gives a new version, which every device takes.
#
#   tools/firmware-version.sh   prints e.g. 0.1.0+3f9c2a71b0de
set -euo pipefail
cd "$(dirname "$0")/.."

base=$(sed -n 's/^version = "\(.*\)"$/\1/p' firmware/xiao/Cargo.toml | head -n 1)
inputs=(
  firmware/rust-toolchain.toml
  firmware/protocol/Cargo.toml firmware/protocol/Cargo.lock firmware/protocol/build.rs firmware/protocol/src
  firmware/xiao
  src/spec/device/main.tsp src/spec/device/tspconfig.yaml src/spec/shared src/spec/package.json src/spec/bun.lock
  tools/firmware-build.sh tools/firmware-image.py tools/firmware-version.sh
)
hash=$(
  {
    printf 'recipe %s\n' "${FIRMWARE_RECIPE:-}"
    find "${inputs[@]}" \( -name target -o -name .embuild -o -name '*.md' \) -prune -o -type f -print \
      | LC_ALL=C sort | xargs -d '\n' sha256sum
  } | sha256sum | cut -c1-12
)
echo "$base+$hash"
