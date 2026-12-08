#!/usr/bin/env bash
# The firmware's host tests: the protocol crate (firmware/protocol), the device contract's types and the logic that
# doesn't need the chip, against the contract's JSON Schema compiled here first. Formatting too, with the pinned
# toolchain's rustfmt. Without firmware/ in the tree there is nothing to test. The firmware image itself needs
# ESP-IDF (firmware/README.md); this needs neither it nor the chip.
#
#   tools/firmware-test.sh   needs bun and rustup: firmware/rust-toolchain.toml pins the nightly, which the first
#                            cargo call installs
set -euo pipefail
cd "$(dirname "$0")/.."

if [[ ! -f firmware/protocol/Cargo.toml ]]; then
  echo "No firmware/protocol in this tree: nothing to test."
  exit 0
fi

deps() { [[ -d node_modules ]] || bun install --frozen-lockfile; }
(cd src/spec && deps && bun run compile:device >/dev/null)
cd firmware/protocol
cargo fmt --check
cargo test --locked
