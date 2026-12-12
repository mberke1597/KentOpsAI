#!/usr/bin/env sh
# fetch-map.ps1 ile ayni isi yapar (Linux/macOS). Bir kez calistirilir, internet gerekir.
# Kullanim: web/scripts/fetch-map.sh [YYYYMMDD] [bbox] [maxzoom]
set -eu
HERE="$(cd "$(dirname "$0")" && pwd)"
WEB="$(dirname "$HERE")"
BIN="$HERE/.bin"
OUT="$WEB/public/map"
VER="1.31.2"
BUILD="${1:-$(date -u -d yesterday +%Y%m%d 2>/dev/null || date -u -v-1d +%Y%m%d)}"
BBOX="${2:-27.9,40.8,29.95,41.6}"
MAXZOOM="${3:-14}"
mkdir -p "$BIN" "$OUT"

if [ ! -x "$BIN/pmtiles" ]; then
  OS="$(uname -s)"; ARCH="$(uname -m)"
  [ "$ARCH" = "aarch64" ] || [ "$ARCH" = "arm64" ] && A=arm64 || A=x86_64
  curl -fsSL "https://github.com/protomaps/go-pmtiles/releases/download/v$VER/go-pmtiles_${VER}_${OS}_${A}.tar.gz" | tar -xz -C "$BIN" pmtiles
fi

"$BIN/pmtiles" extract "https://build.protomaps.com/$BUILD.pmtiles" "$OUT/istanbul.pmtiles" --bbox="$BBOX" --maxzoom="$MAXZOOM"

ASSETS="https://raw.githubusercontent.com/protomaps/basemaps-assets/main"
for f in "Noto Sans Regular" "Noto Sans Medium" "Noto Sans Italic"; do
  mkdir -p "$OUT/fonts/$f"
  enc="$(printf %s "$f" | sed 's/ /%20/g')"
  for r in 0-255 256-511 512-767 7680-7935; do
    curl -fsSL "$ASSETS/fonts/$enc/$r.pbf" -o "$OUT/fonts/$f/$r.pbf"
  done
done
mkdir -p "$OUT/sprites/v4"
for t in light dark; do
  for s in .json .png @2x.json @2x.png; do
    curl -fsSL "$ASSETS/sprites/v4/$t$s" -o "$OUT/sprites/v4/$t$s"
  done
done
ls -lh "$OUT/istanbul.pmtiles"
