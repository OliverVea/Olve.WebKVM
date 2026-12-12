#!/usr/bin/env bash
# Builds the firmware's release image and its `-next` twin into <out-dir>, as WebKVM ships them
# (Devices:FirmwareDirectory):
#
#   firmware.bin, firmware.json            the image, and {"version": …, "sha256": …}
#   next/firmware.bin, next/firmware.json  the same build with the version <version>-next: a second, different
#                                          image to install on top of the first (the beta device's second update)
#   bootloader.bin, partition-table.bin    the build's bootloader and partition table, for a whole flash image
#                                          (tools/firmware-emu.py); WebKVM ships them but never offers them
#
# The version is tools/firmware-version.sh's, or $WEBKVM_VERSION when set (bench images). Needs the ESP-IDF
# toolchain (firmware/README.md, "Toolchain"); with $IDF_PATH set (an ESP-IDF environment, as in the pipeline's
# builder image) the build uses it instead of downloading its own.
#
#   tools/firmware-build.sh <out-dir>
set -euo pipefail
cd "$(dirname "$0")/.."
out=$(realpath -m "${1:?usage: tools/firmware-build.sh <out-dir>}")

version=${WEBKVM_VERSION:-$(tools/firmware-version.sh)}
echo "Firmware $version"

(cd src/spec && { [[ -d node_modules ]] || bun install --frozen-lockfile; } && bun run compile:device >&2)

if [[ -n "${IDF_PATH:-}" ]]; then
  export ESP_IDF_TOOLS_INSTALL_DIR=fromenv
  python=${IDF_PYTHON_ENV_PATH:?IDF_PATH without IDF_PYTHON_ENV_PATH: source export.sh first}/bin/python
else
  python=$(ls -d firmware/xiao/.embuild/espressif/python_env/*/bin/python 2>/dev/null | head -n 1)
fi
(cd firmware/xiao && cargo build --release --locked)
[[ -x "$python" ]] || { echo "No ESP-IDF Python with esptool found" >&2; exit 1; }

release=firmware/xiao/target/riscv32imc-esp-espidf/release
elf=$release/webkvm-xiao
manifest() { printf '{"version": "%s", "sha256": "%s"}\n' "$1" "$2"; }
mkdir -p "$out/next"
sha=$("$python" tools/firmware-image.py "$elf" "$version" "$out/firmware.bin")
manifest "$version" "$sha" > "$out/firmware.json"
next_sha=$("$python" tools/firmware-image.py "$elf" "$version-next" "$out/next/firmware.bin")
manifest "$version-next" "$next_sha" > "$out/next/firmware.json"
cp "$release/bootloader.bin" "$release/partition-table.bin" "$out/"

size=$(stat -c %s "$out/firmware.bin")
slot=$((0x1C0000))
echo "firmware.bin: $size bytes, $((size * 100 / slot))% of an app slot; sha256 $sha"
if ((size > slot)); then
  echo "The image is bigger than an app slot ($slot bytes)" >&2
  exit 1
fi
