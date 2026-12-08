#!/bin/sh
# Installs wkvm, the Olve.WebKVM CLI, from __WKVM_BASE_URL__ (the server that served this script).
#   curl -fsSL __WKVM_BASE_URL__/install.sh | sh
# WKVM_INSTALL_DIR picks the directory (default ~/.local/bin). WKVM_BASE_URL downloads from another address
# of the same server, e.g. its in-cluster Service in a pipeline step.
set -e
base="${WKVM_BASE_URL:-__WKVM_BASE_URL__}"
case "$(uname -s)-$(uname -m)" in
  Linux-x86_64 | Linux-amd64) asset=wkvm-linux-x64 ;;
  Linux-aarch64 | Linux-arm64) asset=wkvm-linux-arm64 ;;
  Darwin-arm64) asset=wkvm-darwin-arm64 ;;
  Darwin-x86_64) asset=wkvm-darwin-x64 ;;
  *) echo "Unsupported platform: $(uname -s) $(uname -m). On Windows: irm $base/install.ps1 | iex" >&2; exit 1 ;;
esac
dest="${WKVM_INSTALL_DIR:-$HOME/.local/bin}"
mkdir -p "$dest"
echo "Downloading $base/download/$asset ..."
curl -fsSL "$base/download/$asset" -o "$dest/wkvm.tmp"
chmod +x "$dest/wkvm.tmp"
mv "$dest/wkvm.tmp" "$dest/wkvm"
echo "Installed $("$dest/wkvm" --version) to $dest/wkvm"
case ":$PATH:" in *":$dest:"*) ;; *) echo "Add $dest to your PATH." ;; esac
