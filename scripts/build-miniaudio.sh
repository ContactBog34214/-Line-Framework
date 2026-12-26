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

NATIVE_LIBS_DIR="$ROOT/Line.Framework.Default/nativeLibs"

# 交叉编译目标：目标 → 输出文件名 / 编译 flags / 链接库。编译器在这些函数里各自探测。
build_target() {
    local T="$1"
    CMD=()
    if [ "$T" = "ios" ]; then
        build_ios
        return $?
    fi
    OUT_DIR="$NATIVE_LIBS_DIR/$T/native"
    case "$T" in
        linux-x64)
            OUT="$OUT_DIR/liblf_audio.so"
            FLAGS=(-O2 -fPIC -shared)
            LIBS=(-lpthread -ldl -lm)
            # 只有宿主本身就是 x86_64 时才允许落到 gcc/cc 上：
            # 在 ARM 宿主上裸 gcc 会编出 ARM ELF 放进 linux-x64 目录（架构错但构建成功）。
            local host_candidates=()
            if [ "$(uname -m)" = "x86_64" ]; then
                host_candidates=(gcc cc)
            fi
            if ! pick_first_cc x86_64-linux-gnu-gcc x86_64-unknown-linux-gnu-gcc "${host_candidates[@]}"; then
                zig_or_fail "x86_64-linux-gnu" "x86_64 Linux" || return 1
            fi
            ;;
        linux-arm64)
            OUT="$OUT_DIR/liblf_audio.so"
            FLAGS=(-O2 -fPIC -shared)
            LIBS=(-lpthread -ldl -lm)
            if ! pick_first_cc aarch64-linux-gnu-gcc aarch64-unknown-linux-gnu-gcc; then
                zig_or_fail "aarch64-linux-gnu" "aarch64 Linux" || return 1
            fi
            ;;
        win-x64)
            OUT="$OUT_DIR/lf_audio.dll"
            FLAGS=(-O2 -shared)
            LIBS=(-lole32 -lwinmm -ldbghelp)
            if ! pick_first_cc x86_64-w64-mingw32-gcc; then
                zig_or_fail "x86_64-windows-gnu" "Windows x64" || return 1
            fi
            ;;
        win-x86)
            OUT="$OUT_DIR/lf_audio.dll"
            FLAGS=(-O2 -shared)
            LIBS=(-lole32 -lwinmm -ldbghelp)
            if ! pick_first_cc i686-w64-mingw32-gcc; then
                zig_or_fail "x86-windows-gnu" "Windows x86" || return 1
            fi
            ;;
        win-arm64)
            OUT="$OUT_DIR/lf_audio.dll"
            FLAGS=(-O2 -shared)
            LIBS=(-lole32 -lwinmm -ldbghelp)
            if ! pick_first_cc aarch64-w64-mingw32-gcc; then
                zig_or_fail "aarch64-windows-gnu" "Windows arm64" || return 1
            fi
            ;;
        osx-x64|osx-arm64)
            # 两个 osx 目标都出同一份 universal fat dylib（x86_64 + arm64），各放一份到自己的 RID 目录。
            # -DMA_NO_RUNTIME_LINKING：直接链框架（默认运行时 dlopen 过不了 Apple 公证）。
            # 必须显式给 macOS 部署目标：不写就取 SDK 默认值（新 SDK 会写成 minos 26.0，
            # 老 macOS 上直接加载失败）。arm64 最低就是 macOS 11（Big Sur）。
            local macos_min="${MACOS_MIN:-11.0}"
            OUT="$OUT_DIR/liblf_audio.dylib"
            FLAGS=(-O2 -fPIC -dynamiclib -arch x86_64 -arch arm64 -mmacosx-version-min="$macos_min" -DMA_NO_RUNTIME_LINKING)
            LIBS=(-lpthread -lm -framework CoreFoundation -framework CoreAudio -framework AudioToolbox)
            if [ -n "${CC:-}" ]; then
                # shellcheck disable=SC2206
                CMD=($CC)
            elif [ "$(uname -s)" = "Darwin" ]; then
                CMD=(clang)
            else
                # macOS 目标需要 Apple SDK 的系统头（CoreAudio 等），zig 不捆绑；
                # 只能在 macOS 上编（CI 用 macos runner），或由调用方用 CC 指定 osxcross 等工具链。
                echo "build-miniaudio: macOS target '$T' needs the Apple SDK (build it on macOS, or set CC)" >&2
                return 1
            fi
            ;;
        android-arm64|android-arm|android-x64)
            OUT="$OUT_DIR/liblf_audio.so"
            FLAGS=(-O2 -fPIC -shared)
            LIBS=(-ldl -lm)
            local ndk_clang=""
            local ndk="${ANDROID_NDK_HOME:-${ANDROID_NDK_ROOT:-}}"
            if [ -n "$ndk" ]; then
                local ndk_bin
                ndk_bin="$(ls -d "$ndk"/toolchains/llvm/prebuilt/*/bin 2>/dev/null | head -1 || true)"
                case "$T" in
                    android-arm64) ndk_clang="$ndk_bin/aarch64-linux-android21-clang" ;;
                    android-arm)   ndk_clang="$ndk_bin/armv7a-linux-androideabi21-clang" ;;
                    android-x64)   ndk_clang="$ndk_bin/x86_64-linux-android21-clang" ;;
                esac
            fi
            if [ -n "${CC:-}" ]; then
                # shellcheck disable=SC2206
                CMD=($CC)
            elif [ -n "$ndk_clang" ] && [ -x "$ndk_clang" ]; then
                CMD=("$ndk_clang")
            else
                local zt=""
                case "$T" in
                    android-arm64) zt="aarch64-linux-android" ;;
                    android-arm)   zt="arm-linux-androideabi" ;;
                    android-x64)   zt="x86_64-linux-android" ;;
                esac
                zig_or_fail "$zt" "Android $T" || return 1
            fi
            ;;
        *)
            echo "build-miniaudio: target '$T' is not implemented yet" >&2
            return 2
            ;;
    esac

    mkdir -p "$OUT_DIR"
    "${CMD[@]}" "${FLAGS[@]}" -std=c11 \
        -I"$NATIVE_DIR" \
        "$SRC" \
        -o "$OUT" \
        "${LIBS[@]}"

    # zig cc 在 Windows 目标下会额外产出导入库 / 调试符号（.lib/.pdb），只需要 DLL。
    case "$T" in
        win-*) rm -f "$OUT_DIR"/*.pdb "$OUT_DIR"/*.lib ;;
    esac

    echo "built [$T] $OUT"
}

# iOS：真机（arm64）+ 模拟器（arm64 + x86_64）两个切片各成 framework，再 xcodebuild 成 xcframework。
# 只能在 macOS + Xcode 上跑。产物：nativeLibs/ios/lf_audio.xcframework。
build_ios() {
    if [ "$(uname -s)" != "Darwin" ]; then
        echo "build-miniaudio: target 'ios' needs macOS with Xcode" >&2
        return 1
    fi

    local deploy="${IOS_MIN:-12.2}"
    local work="$NATIVE_LIBS_DIR/ios/.build"
    local out="$NATIVE_LIBS_DIR/ios/lf_audio.xcframework"
    rm -rf "$work" "$out"
    mkdir -p "$work"

    # 拼一个切片 framework：$1=sdk $2=SupportedPlatforms 值 $3=arch 参数 $4=version-min 参数
    build_ios_slice() {
        local sdk="$1" platform="$2" archs="$3" minflag="$4"
        local fw="$work/$sdk/lf_audio.framework"
        mkdir -p "$fw"

        # miniaudio 在 iOS（MA_APPLE_MOBILE）下含 Objective-C 代码，必须 -x objective-c；
        # 该宏下 miniaudio 自动禁用运行时 dlopen，直接链框架。
        # shellcheck disable=SC2086
        xcrun --sdk "$sdk" clang -x objective-c -O2 -fPIC -dynamiclib \
            $archs "$minflag" \
            -install_name "@rpath/lf_audio.framework/lf_audio" \
            -I"$NATIVE_DIR" "$SRC" \
            -framework Foundation -framework AVFoundation -framework AudioToolbox \
            -framework CoreAudio -framework CoreFoundation \
            -lpthread -lm \
            -o "$fw/lf_audio"

        # Info.plist 必须有 MinimumOSVersion（App Store 校验必需）与 CFBundleSupportedPlatforms。
        cat > "$fw/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key><string>en</string>
    <key>CFBundleExecutable</key><string>lf_audio</string>
    <key>CFBundleIdentifier</key><string>com.lineframework.audio</string>
    <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
    <key>CFBundleName</key><string>lf_audio</string>
    <key>CFBundlePackageType</key><string>FMWK</string>
    <key>CFBundleShortVersionString</key><string>${MINIAUDIO_VERSION}</string>
    <key>CFBundleVersion</key><string>${MINIAUDIO_VERSION}</string>
    <key>CFBundleSupportedPlatforms</key>
    <array><string>${platform}</string></array>
    <key>MinimumOSVersion</key><string>${deploy}</string>
</dict>
</plist>
PLIST
    }

    build_ios_slice iphoneos iPhoneOS "-arch arm64" "-miphoneos-version-min=$deploy"
    build_ios_slice iphonesimulator iPhoneSimulator "-arch arm64 -arch x86_64" "-mios-simulator-version-min=$deploy"

    xcodebuild -create-xcframework \
        -framework "$work/iphoneos/lf_audio.framework" \
        -framework "$work/iphonesimulator/lf_audio.framework" \
        -output "$out" >/dev/null

    rm -rf "$work"
    echo "built [ios] $out"
}

# 找不到专用交叉编译器时用 zig cc 兜底：zig_or_fail <zig-target> <显示名>
zig_or_fail() {
    local zig_target="$1"
    local label="$2"
    if command -v zig >/dev/null 2>&1; then
        CMD=(zig cc -target "$zig_target")
        return 0
    fi
    echo "build-miniaudio: no $label compiler found (need a cross gcc/NDK or zig, or set CC)" >&2
    return 1
}

ALL_TARGETS="linux-x64 linux-arm64 win-x64 win-x86 win-arm64 osx-x64 osx-arm64 android-arm64 android-arm android-x64 ios"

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

    "${CMD[@]}" "${FLAGS[@]}" -std=c11 \
        -I"$NATIVE_DIR" \
        "$SRC" \
        -o "$OUT" \
        "${LIBS[@]}"
    echo "built $OUT"
elif [ "$TARGET" = "all" ]; then
    failed=0
    for t in $ALL_TARGETS; do
        build_target "$t" || { echo "build-miniaudio: target $t FAILED" >&2; failed=1; }
    done
    exit "$failed"
else
    build_target "$TARGET"
fi
