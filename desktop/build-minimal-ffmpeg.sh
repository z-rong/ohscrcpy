#!/bin/bash
# ═══════════════════════════════════════════════════════════════════════════════
#  构建「只带 h264 解码器」的精简 ffmpeg（Windows x64）
#
#  为什么需要它：
#    官方发布的 ffmpeg.exe 是 111 MB 全量构建 —— 290 个解码器、119 个编码器、
#    533 个滤镜。而 ohscrcpy Desktop 只需要「h264 解码 + rawvideo 输出」，
#    其余全部用不到。裁剪后体积 3.6 MB，降到原来的 3.2%。
#
#  ⚠ 必须保留的两样东西（都是踩过坑才加回来的）：
#
#    1. **swscale + avfilter + scale 滤镜**
#       硬件解码（dxva2/d3d11va）的输出留在 GPU 显存里，格式是 dxva2_vld /
#       d3d11va。要求输出 CPU 内存格式（yuv420p）就必须经 swscale 回读。
#       砍掉 swscale 会导致硬解**完全无法使用**，全程软解 —— 在 Windows 10
#       机器上表现为明显卡顿，而日志里一切"正常"，极难排查。
#
#    2. **不启用 --disable-asm**
#       砍掉 SIMD 后单线程 1080p 解码从 236 fps 掉到 134 fps（慢 43%）。
#       但 GCC 16 编译 ffmpeg 6.0 的 h264dec.c 时会生成非法的 `shrl $-16`
#       （移位量为负）—— 这是 GCC 的代码生成 bug。所以改用 **clang** 编译。
#
#  前置条件（MSYS2 UCRT64 环境）：
#    pacman -S mingw-w64-ucrt-x86_64-gcc mingw-w64-ucrt-x86_64-clang make nasm
#
#  用法：
#    bash build-minimal-ffmpeg.sh
#    产物：desktop/Assets/ffmpeg.exe
# ═══════════════════════════════════════════════════════════════════════════════

set -e

# ── 路径 ────────────────────────────────────────────────────────────────────
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
BUILD_ROOT="${FFMPEG_BUILD_DIR:-/c/Users/$USER/workspace/_ffmpeg_min}"
FFMPEG_VER="${FFMPEG_VERSION:-6.0}"

SRC_DIR="$BUILD_ROOT/ffmpeg-$FFMPEG_VER"
TARBALL="$BUILD_ROOT/ffmpeg-$FFMPEG_VER.tar.xz"
OUT_EXE="$SCRIPT_DIR/Assets/ffmpeg.exe"

# ── 环境 ────────────────────────────────────────────────────────────────────
export PATH="/ucrt64/bin:/usr/bin:$PATH"

echo "==> 检查工具链"
for tool in clang make nasm; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        echo "错误：找不到 $tool"
        echo "  请先执行： pacman -S mingw-w64-ucrt-x86_64-clang make nasm"
        exit 1
    fi
    echo "    $tool: $(command -v "$tool")"
done

# ffmpeg configure 期望 <prefix>ar 等工具，但 UCRT64 只有 ar.exe / gcc-ar.exe。
# 建一个 shim 目录，把这些名字补齐。
SHIM="$BUILD_ROOT/shim"
mkdir -p "$SHIM"
for tool in ar nm ranlib strip objcopy; do
    if [ -x "/ucrt64/bin/x86_64-w64-mingw32-$tool.exe" ]; then
        ln -sf "/ucrt64/bin/x86_64-w64-mingw32-$tool.exe" "$SHIM/x86_64-w64-mingw32-$tool"
    elif [ -x "/ucrt64/bin/$tool.exe" ]; then
        ln -sf "/ucrt64/bin/$tool.exe" "$SHIM/x86_64-w64-mingw32-$tool"
    fi
done
export PATH="$SHIM:$PATH"
echo "    shim 已就绪：$SHIM"

# ── 源码 ────────────────────────────────────────────────────────────────────
mkdir -p "$BUILD_ROOT"
if [ ! -d "$SRC_DIR" ]; then
    if [ ! -f "$TARBALL" ]; then
        echo "==> 下载 ffmpeg $FFMPEG_VER 源码"
        curl -# -L -o "$TARBALL" "https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VER.tar.xz"
    fi
    echo "==> 解压"
    tar -xf "$TARBALL" -C "$BUILD_ROOT"
fi

cd "$SRC_DIR"

# ── 配置 ────────────────────────────────────────────────────────────────────
echo "==> 配置（h264 解码 + rawvideo 输出 + 硬解）"
make distclean >/dev/null 2>&1 || true

./configure \
    --disable-everything \
    --disable-doc \
    --disable-avdevice \
    --disable-postproc \
    --disable-network \
    --disable-iconv \
    --disable-zlib \
    --disable-bzlib \
    --disable-lzma \
    --disable-sdl2 \
    --disable-xlib \
    --disable-debug \
    --enable-decoder=h264 \
    --enable-demuxer=h264 \
    --enable-parser=h264 \
    --enable-protocol=file,pipe \
    --enable-muxer=rawvideo \
    --enable-encoder=rawvideo \
    --enable-swscale \
    --enable-avfilter \
    --enable-filter=scale \
    --enable-hwaccel=h264_dxva2 \
    --enable-hwaccel=h264_d3d11va \
    --enable-ffmpeg \
    --disable-ffplay \
    --disable-ffprobe \
    --arch=x86_64 \
    --target-os=mingw32 \
    --cross-prefix=x86_64-w64-mingw32- \
    --enable-static \
    --disable-shared \
    --cc=clang --cxx=clang++ \
    --extra-cflags=-O2 \
    > /tmp/ffmpeg-configure.log 2>&1

echo "    configure 完成（详情 /tmp/ffmpeg-configure.log）"

# ── 编译 ────────────────────────────────────────────────────────────────────
echo "==> 编译（约 2-3 分钟）"
make -j8 > /tmp/ffmpeg-make.log 2>&1 || {
    echo "编译失败，日志尾部："
    tail -30 /tmp/ffmpeg-make.log
    exit 1
}

if [ ! -f ffmpeg.exe ]; then
    echo "错误：没生成 ffmpeg.exe"
    exit 1
fi

# ── 校验 ────────────────────────────────────────────────────────────────────
echo "==> 校验产物"
mkdir -p "$(dirname "$OUT_EXE")"
cp ffmpeg.exe "$OUT_EXE"

SIZE=$(stat -c%s "$OUT_EXE")
SIZE_MB=$(awk "BEGIN{printf \"%.2f\", $SIZE/1048576}")
echo "    体积: $SIZE_MB MB（完整构建 111 MB）"

# 必须有 h264 解码器
if "$OUT_EXE" -hide_banner -decoders 2>/dev/null | grep -q 'h264'; then
    echo "    h264 解码器: ✓"
else
    echo "错误：没有 h264 解码器"
    exit 1
fi

# 必须有硬解（否则 Win10 上会卡顿）
HW=$("$OUT_EXE" -hide_banner -hwaccels 2>/dev/null | grep -cE 'd3d11va|dxva2' || true)
if [ "$HW" -ge 1 ]; then
    echo "    硬件加速: ✓ ($("$OUT_EXE" -hide_banner -hwaccels 2>/dev/null | grep -E 'd3d11va|dxva2' | tr '\n' ' '))"
else
    echo "错误：没有 d3d11va/dxva2 硬解支持 —— Win10 上会卡顿"
    exit 1
fi

# 必须有 swscale（硬解回读必需）
if "$OUT_EXE" -hide_banner -filters 2>/dev/null | grep -q ' scale '; then
    echo "    scale 滤镜: ✓（硬解回读必需）"
else
    echo "错误：缺少 scale 滤镜，硬解无法回读到内存"
    exit 1
fi

echo
echo "完成：$OUT_EXE"
