#!/usr/bin/env bash
# Copyright (c) 2026 Ioannis Brant-Ioannidis
# SPDX-License-Identifier: MIT
#
# Downloads the fbmcp-w release that .github/dependencies.env pins (FBMCP_W_REF) for one platform and unpacks it
# into a folder: the binary (fbmcp), its runtimes/ and integrity.json land directly in that folder.
#
#   scripts/fetch-fbmcp-w.sh <macos-arm64|linux-x64|linux-arm64> <folder>
#
# Needs gh (GH_TOKEN in CI). Prints the binary's path.
set -euo pipefail
platform="$1"
dest="$2"
here="$(cd "$(dirname "$0")/.." && pwd)"
ref="${FBMCP_W_REF:-$(grep -E '^FBMCP_W_REF=' "$here/.github/dependencies.env" | cut -d= -f2)}"
version="${ref#v}"
name="fbmcp-w-$version-$platform"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
asset="$name.tar.gz"
gh release download "$ref" --repo fbmcp/fbmcp-w --pattern "$asset" --pattern "fbmcp-w-$version-SHA256SUMS.txt" --dir "$tmp"
(cd "$tmp" && grep " $asset\$" "fbmcp-w-$version-SHA256SUMS.txt" | { sha256sum -c - 2>/dev/null || shasum -a 256 -c -; }) >&2
mkdir -p "$tmp/x"
tar -xzf "$tmp/$asset" -C "$tmp/x"
mkdir -p "$dest"
src="$tmp/x/$name"
[ -d "$src" ] || src="$tmp/x"
cp "$src/fbmcp" "$dest/"
cp -R "$src/runtimes" "$dest/"
# The signed manifest of the binary and runtimes/: fbmcp-w refuses to start without it.
cp "$src/integrity.json" "$dest/"
chmod +x "$dest/fbmcp"
echo "$(cd "$dest" && pwd)/fbmcp"
