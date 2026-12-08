#!/usr/bin/env bash
# Copyright (c) 2026 Ioannis Brant-Ioannidis
# SPDX-License-Identifier: MIT
#
# Downloads the fbmcp-w release that .github/dependencies.env pins (FBMCP_W_REF) for one platform and unpacks it
# into a folder: the binary (fbmcp or fbmcp.exe), its runtimes/ and integrity.json land directly in that folder.
#
#   scripts/fetch-fbmcp-w.sh <macos-arm64|linux-x64|linux-arm64|windows-x64> <folder>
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
case "$platform" in
  windows-*) asset="$name.zip" ;;
  *) asset="$name.tar.gz" ;;
esac
gh release download "$ref" --repo fbmcp/fbmcp-w --pattern "$asset" --pattern "fbmcp-w-$version-SHA256SUMS.txt" --dir "$tmp"
(cd "$tmp" && grep " $asset\$" "fbmcp-w-$version-SHA256SUMS.txt" | { sha256sum -c - 2>/dev/null || shasum -a 256 -c -; }) >&2
case "$asset" in
  *.zip) unzip -q "$tmp/$asset" -d "$tmp/x" ;;
  *) mkdir -p "$tmp/x" && tar -xzf "$tmp/$asset" -C "$tmp/x" ;;
esac
mkdir -p "$dest"
src="$tmp/x/$name"
[ -d "$src" ] || src="$tmp/x"
exe=fbmcp
case "$platform" in windows-*) exe=fbmcp.exe ;; esac
cp "$src/$exe" "$dest/"
cp -R "$src/runtimes" "$dest/"
# The signed manifest of the binary and runtimes/: fbmcp-w refuses to start without it.
cp "$src/integrity.json" "$dest/"
chmod +x "$dest/$exe"
# Git Bash on Windows: print C:/... (pwd -W), which .NET can open, not /c/...
dir="$(cd "$dest" && { pwd -W 2>/dev/null || pwd; })"
echo "$dir/$exe"
