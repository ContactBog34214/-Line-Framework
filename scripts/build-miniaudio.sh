#!/usr/bin/env bash
# 编译 Default 的 miniaudio 原生库：
#   Linux  -> Line.Framework.Default/Audio/Native/liblf_audio.so
#   macOS  -> Line.Framework.Default/Audio/Native/liblf_audio.dylib
#   Windows(mingw/msys) -> Line.Framework.Default/Audio/Native/lf_audio.dll
# 用法：scripts/build-miniaudio.sh   （可由 Line.Framework.Default 的 MSBuild BeforeBuild 目标自动调用）
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NATIVE_DIR="$ROOT/Line.Framework.Default/Audio/Native"
SRC="$NATIVE_DIR/lf_audio_native.c"

# 选编译器：优先 $CC，否则在 cc / gcc / clang 里找一个
CC_BIN="${CC:-}"
if [ -z "$CC_BIN" ]; then
    for candidate in cc gcc clang; do
        if command -v "$candidate" >/dev/null 2>&1; then
            CC_BIN="$candidate"
            break
        fi
    done
fi
if [ -z "$CC_BIN" ]; then
    echo "build-miniaudio: no C compiler found (need cc/gcc/clang or set CC)" >&2
    exit 1
fi

UNAME="$(uname -s | tr '[:upper:]' '[:lower:]')"
case "$UNAME" in
    darwin*)
        OUT="$NATIVE_DIR/liblf_audio.dylib"
        FLAGS=(-O2 -fPIC -dynamiclib)
        LIBS=(-lpthread -lm)
        ;;
    mingw* | msys* | cygwin*)
        OUT="$NATIVE_DIR/lf_audio.dll"
        FLAGS=(-O2 -shared)
        LIBS=(-lole32 -lwinmm -ldbghelp)
        ;;
    *)
        # Linux（含其它类 Unix）
        OUT="$NATIVE_DIR/liblf_audio.so"
        FLAGS=(-O2 -fPIC -shared)
        LIBS=(-lpthread -ldl -lm)
        ;;
esac

"$CC_BIN" "${FLAGS[@]}" -std=c11 \
    -I"$NATIVE_DIR" \
    "$SRC" \
    -o "$OUT" \
    "${LIBS[@]}"

echo "built $OUT"
