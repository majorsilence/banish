#!/usr/bin/env bash
# Builds .deb and .rpm packages from the published programs.
#   packaging/build-linux-packages.sh <version> <linux-x64|linux-arm64> <dir with banish, banish-agent, banish-api> <out dir> [nfpm config]
# For the native build pass packaging/linux/nfpm-native.yaml and a directory with banish, banish-agent and libe_sqlite3.so.
# Needs nfpm (https://nfpm.goreleaser.com) on the PATH. Run it from the repository root.
set -euo pipefail
VERSION="${1:?version}"; RID="${2:?rid}"; SRC="${3:?binary dir}"; OUT="${4:?output dir}"; CONFIG="${5:-packaging/linux/nfpm.yaml}"
case "$RID" in
  linux-x64)   export ARCH=amd64 ;;
  linux-arm64) export ARCH=arm64 ;;
  *) echo "unsupported rid $RID" >&2; exit 1 ;;
esac
export VERSION SRC
mkdir -p "$OUT"
for fmt in deb rpm; do
  nfpm package --config "$CONFIG" --packager "$fmt" --target "$OUT/"
done
ls -l "$OUT"
