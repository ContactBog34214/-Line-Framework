#!/usr/bin/env bash
# 编译 Default 的 miniaudio 原生库（liblf_audio.so）。
# 用法：scripts/build-miniaudio.sh
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NATIVE_DIR="$ROOT/Line.Framework.Default/Audio/Native"

CC_BIN="${CC:-cc}"
"$CC_BIN" -O2 -fPIC -shared -std=c11 \
    -I"$NATIVE_DIR" \
    "$NATIVE_DIR/lf_audio_native.c" \
    -o "$NATIVE_DIR/liblf_audio.so" \
    -lpthread -ldl -lm

echo "built $NATIVE_DIR/liblf_audio.so"
