#!/bin/sh
# Installs wkvm, the Olve.WebKVM CLI, and olve (the shared sign-in of the Olve CLIs), from
# __WKVM_BASE_URL__ (the server that served this script).
#   curl -fsSL __WKVM_BASE_URL__/install.sh | sh
# WKVM_INSTALL_DIR picks the directory (default ~/.local/bin). WKVM_BASE_URL downloads from another address
# of the same server, e.g. its in-cluster Service in a pipeline step.
set -e
base="${WKVM_BASE_URL:-__WKVM_BASE_URL__}"
case "$(uname -s)-$(uname -m)" in
  Linux-x86_64 | Linux-amd64) platform=linux-x64 ;;
  Linux-aarch64 | Linux-arm64) platform=linux-arm64 ;;
  Darwin-arm64) platform=darwin-arm64 ;;
  Darwin-x86_64) platform=darwin-x64 ;;
  *) echo "Unsupported platform: $(uname -s) $(uname -m). On Windows: irm $base/install.ps1 | iex" >&2; exit 1 ;;
esac
dest="${WKVM_INSTALL_DIR:-$HOME/.local/bin}"
mkdir -p "$dest"
# olve is the shared sign-in of the Olve CLIs (`olve login`), for instances on the central Dex.
for cli in wkvm olve; do
  echo "Downloading $base/download/$cli-$platform ..."
  curl -fsSL "$base/download/$cli-$platform" -o "$dest/$cli.tmp"
  chmod +x "$dest/$cli.tmp"
  mv "$dest/$cli.tmp" "$dest/$cli"
  echo "Installed $("$dest/$cli" --version) to $dest/$cli"
done
case ":$PATH:" in *":$dest:"*) ;; *) echo "Add $dest to your PATH." ;; esac
