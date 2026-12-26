#!/usr/bin/env bash
# 编译 Default 的 miniaudio 原生库：
#   Linux  -> Line.Framework.Default/Audio/Native/liblf_audio.so
#   macOS  -> Line.Framework.Default/Audio/Native/liblf_audio.dylib
#   Windows(mingw/msys) -> Line.Framework.Default/Audio/Native/lf_audio.dll
# 用法：
#   scripts/build-miniaudio.sh                    # 按宿主 OS 编，产物放 Audio/Native/（本地开发用）
#   scripts/build-miniaudio.sh --target <rid>     # 交叉编译指定目标，产物放 Audio/Native/runtimes/<rid>/native/
#     （目前支持 linux-x64 / linux-arm64 / win-x64；其余目标见 docs/native-build.md）
# 可由 Line.Framework.Default 的 MSBuild BeforeBuild 目标自动调用。
#
# miniaudio.h（约 4MB 单头文件）不进仓库：首次构建时从上游按固定 tag 拉取并校验 SHA-256，
# 之后缓存在 Audio/Native/miniaudio.h（已 .gitignore）。仓库里只留 9KB 的 C 薄封装。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NATIVE_DIR="$ROOT/Line.Framework.Default/Audio/Native"
SRC="$NATIVE_DIR/lf_audio_native.c"
HEADER="$NATIVE_DIR/miniaudio.h"

# 固定上游版本 + 哈希（与仓库曾经提交过的 miniaudio.h 逐字节一致）：
# 换版本时两个值一起改，并在 docs/audio.md 里同步。
MINIAUDIO_VERSION="0.11.22"
MINIAUDIO_SHA256="9019743287e443c55e5737a7297f38e5e358561701d6db2d905afb114390c410"
MINIAUDIO_URL="https://raw.githubusercontent.com/mackron/miniaudio/${MINIAUDIO_VERSION}/miniaudio.h"

sha256_of() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | awk '{print $1}'
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$1" | awk '{print $1}'
    else
        return 1
    fi
}

ensure_header() {
    if [ -f "$HEADER" ]; then
        if [ "$(sha256_of "$HEADER" 2>/dev/null || true)" = "$MINIAUDIO_SHA256" ]; then
            return 0
        fi
        echo "build-miniaudio: cached miniaudio.h is stale/corrupt; fetching ${MINIAUDIO_VERSION} again" >&2
        rm -f "$HEADER"
    fi

    if ! command -v sha256sum >/dev/null 2>&1 && ! command -v shasum >/dev/null 2>&1; then
        echo "build-miniaudio: need sha256sum or shasum to verify miniaudio.h" >&2
        exit 1
    fi

    echo "build-miniaudio: fetching miniaudio.h ${MINIAUDIO_VERSION} from upstream ..."
    TMP="$(mktemp "${TMPDIR:-/tmp}/miniaudio.h.XXXXXX")"

    if command -v curl >/dev/null 2>&1; then
        curl -fsSL --retry 3 --connect-timeout 15 -o "$TMP" "$MINIAUDIO_URL"
    elif command -v wget >/dev/null 2>&1; then
        wget -q -O "$TMP" "$MINIAUDIO_URL"
    else
        echo "build-miniaudio: need curl or wget to fetch miniaudio.h" >&2
        rm -f "$TMP"
        exit 1
    fi

    ACTUAL="$(sha256_of "$TMP" 2>/dev/null || true)"
    if [ "$ACTUAL" != "$MINIAUDIO_SHA256" ]; then
        rm -f "$TMP"
        echo "build-miniaudio: miniaudio.h SHA-256 mismatch (expected $MINIAUDIO_SHA256, got ${ACTUAL:-<unknown>})" >&2
        exit 1
    fi

    mv "$TMP" "$HEADER"
    echo "build-miniaudio: cached $HEADER"
}

# 目标参数：--target <rid>（也可用 --target=<rid>）
TARGET=""
if [ $# -gt 0 ]; then
    case "$1" in
        --target)
            TARGET="${2:?--target 需要一个目标名（如 linux-arm64）}"
            ;;
        --target=*)
            TARGET="${1#--target=}"
            ;;
        *)
            echo "build-miniaudio: unknown argument '$1' (usage: build-miniaudio.sh [--target <rid>])" >&2
            exit 2
            ;;
    esac
fi

ensure_header

CMD=()
FLAGS=()
LIBS=()

# 选编译器：优先 $CC（可带参数，如 CC="zig cc -target ..."）
pick_cc() {
    if [ -n "${CC:-}" ]; then
        # shellcheck disable=SC2206
        CMD=($CC)
        return 0
    fi
    for candidate in cc gcc clang; do
        if command -v "$candidate" >/dev/null 2>&1; then
            CMD=("$candidate")
            return 0
        fi
    done
    return 1
}

pick_first_cc() {
    if [ -n "${CC:-}" ]; then
        # shellcheck disable=SC2206
        CMD=($CC)
        return 0
    fi
    for candidate in "$@"; do
        if command -v "$candidate" >/dev/null 2>&1; then
            CMD=("$candidate")
            return 0
        fi
    done
    return 1
}

if [ -z "$TARGET" ]; then
    # ---- 宿主构建（本地开发，产物放 Audio/Native/ 根） ----
    OUT_DIR="$NATIVE_DIR"
    if ! pick_cc; then
        echo "build-miniaudio: no C compiler found (need cc/gcc/clang or set CC)" >&2
        exit 1
    fi

    UNAME="$(uname -s | tr '[:upper:]' '[:lower:]')"
    case "$UNAME" in
        darwin*)
            OUT="$OUT_DIR/liblf_audio.dylib"
            FLAGS=(-O2 -fPIC -dynamiclib)
            LIBS=(-lpthread -lm)
            ;;
        mingw* | msys* | cygwin*)
            OUT="$OUT_DIR/lf_audio.dll"
            FLAGS=(-O2 -shared)
            LIBS=(-lole32 -lwinmm -ldbghelp)
            ;;
        *)
            # Linux（含其它类 Unix）
            OUT="$OUT_DIR/liblf_audio.so"
            FLAGS=(-O2 -fPIC -shared)
            LIBS=(-lpthread -ldl -lm)
            ;;
    esac
else
    # ---- 交叉编译（按目标 RID，产物放 runtimes/<rid>/native/） ----
    OUT_DIR="$NATIVE_DIR/runtimes/$TARGET/native"
    case "$TARGET" in
        linux-x64)
            OUT="$OUT_DIR/liblf_audio.so"
            FLAGS=(-O2 -fPIC -shared)
            LIBS=(-lpthread -ldl -lm)
            if ! pick_first_cc x86_64-linux-gnu-gcc x86_64-unknown-linux-gnu-gcc gcc cc; then
                if command -v zig >/dev/null 2>&1; then
                    CMD=(zig cc -target x86_64-linux-gnu)
                else
                    echo "build-miniaudio: no x86_64 Linux compiler found (need x86_64-linux-gnu-gcc or zig, or set CC)" >&2
                    exit 1
                fi
            fi
            ;;
        linux-arm64)
            OUT="$OUT_DIR/liblf_audio.so"
            FLAGS=(-O2 -fPIC -shared)
            LIBS=(-lpthread -ldl -lm)
            if ! pick_first_cc aarch64-linux-gnu-gcc aarch64-unknown-linux-gnu-gcc; then
                if command -v zig >/dev/null 2>&1; then
                    CMD=(zig cc -target aarch64-linux-gnu)
                else
                    echo "build-miniaudio: no aarch64 cross compiler found (need aarch64-linux-gnu-gcc or zig, or set CC)" >&2
                    exit 1
                fi
            fi
            ;;
        win-x64)
            OUT="$OUT_DIR/lf_audio.dll"
            FLAGS=(-O2 -shared)
            LIBS=(-lole32 -lwinmm -ldbghelp)
            if ! pick_first_cc x86_64-w64-mingw32-gcc; then
                if command -v zig >/dev/null 2>&1; then
                    CMD=(zig cc -target x86_64-windows-gnu)
                else
                    echo "build-miniaudio: no Windows x64 cross compiler found (need x86_64-w64-mingw32-gcc or zig, or set CC)" >&2
                    exit 1
                fi
            fi
            ;;
        *)
            echo "build-miniaudio: target '$TARGET' is not implemented yet (supported: linux-x64, linux-arm64, win-x64)" >&2
            exit 2
            ;;
    esac
    mkdir -p "$OUT_DIR"
fi

"${CMD[@]}" "${FLAGS[@]}" -std=c11 \
    -I"$NATIVE_DIR" \
    "$SRC" \
    -o "$OUT" \
    "${LIBS[@]}"

echo "built $OUT"

# zig cc 在 Windows 目标下会额外产出导入库 / 调试符号（.lib/.pdb），只需要 DLL。
if [ "$TARGET" = "win-x64" ]; then
    rm -f "$OUT_DIR"/*.pdb "$OUT_DIR"/*.lib
fi
