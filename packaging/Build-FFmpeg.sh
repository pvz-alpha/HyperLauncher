#!/usr/bin/env bash
# 为 HyperLauncher 交叉编译最小依赖的 Windows x64 LGPL-3.0 FFmpeg 共享库。
# 仅保留动态壁纸视频解码与像素格式转换所需的组件，不修改 FFmpeg 源码。
#
# 运行环境要求（Linux / WSL）：
#   x86_64-w64-mingw32-gcc, make, perl, tar, curl (或预先下载源码包), nasm (>= 2.16，若未安装会自动编译)
#
# 用法：
#   bash packaging/Build-FFmpeg.sh [输出目录]
# 默认输出到 HyperLauncher/runtimes/win-x64/native

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
OUTPUT_DIR="${1:-$REPO_ROOT/HyperLauncher/runtimes/win-x64/native}"

FFMPEG_TAG="n9.0.3"
FFMPEG_COMMIT="76c070aa057b590b75343e848f8b98b03c496572"
FFMPEG_URL="https://github.com/FFmpeg/FFmpeg/archive/refs/tags/${FFMPEG_TAG}.tar.gz"
FFMPEG_SHA256="c29fc47a22563cefcb860cdd38c9defbf839d6ea81604229dda95415caca996f"

NASM_VERSION="2.16.03"
NASM_URL="https://www.nasm.us/pub/nasm/releasebuilds/${NASM_VERSION}/nasm-${NASM_VERSION}.tar.gz"
NASM_SHA256="5bc940dd8a4245686976a8f7e96ba9340a0915f2d5b88356874890e207bdb581"

WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/hyperlauncher-ffmpeg.XXXXXX")"
trap 'rm -rf "$WORK_DIR"' EXIT

verify_sha256() {
  local file="$1"
  local expected="$2"
  local actual
  actual="$(sha256sum "$file" | awk '{print $1}')"
  if [[ "$actual" != "$expected" ]]; then
    echo "SHA-256 校验失败: $file" >&2
    echo "  期望: $expected" >&2
    echo "  实际: $actual" >&2
    exit 1
  fi
}

if ! command -v x86_64-w64-mingw32-gcc >/dev/null 2>&1; then
  echo "缺少 x86_64-w64-mingw32-gcc（请安装 mingw-w64）。" >&2
  exit 1
fi

if ! command -v nasm >/dev/null 2>&1; then
  echo "=== 未检测到 nasm，临时构建 NASM ${NASM_VERSION} ==="
  curl -fsSL "$NASM_URL" -o "$WORK_DIR/nasm.tar.gz"
  verify_sha256 "$WORK_DIR/nasm.tar.gz" "$NASM_SHA256"
  tar -xzf "$WORK_DIR/nasm.tar.gz" -C "$WORK_DIR"
  (
    cd "$WORK_DIR/nasm-${NASM_VERSION}"
    ./configure --prefix="$WORK_DIR/tools" >/dev/null
    make -j"$(nproc)" nasm >/dev/null
    mkdir -p "$WORK_DIR/tools/bin"
    cp nasm "$WORK_DIR/tools/bin/nasm"
  )
  export PATH="$WORK_DIR/tools/bin:$PATH"
fi

echo "=== 下载并校验 FFmpeg ${FFMPEG_TAG} (${FFMPEG_COMMIT}) ==="
curl -fsSL "$FFMPEG_URL" -o "$WORK_DIR/ffmpeg.tar.gz"
verify_sha256 "$WORK_DIR/ffmpeg.tar.gz" "$FFMPEG_SHA256"
tar -xzf "$WORK_DIR/ffmpeg.tar.gz" -C "$WORK_DIR"

echo "=== 配置并编译 FFmpeg ${FFMPEG_TAG} (win64 LGPL-3.0 minimal shared) ==="
cd "$WORK_DIR/FFmpeg-${FFMPEG_TAG}"
./configure \
  --prefix="$WORK_DIR/install" \
  --arch=x86_64 \
  --target-os=mingw32 \
  --cross-prefix=x86_64-w64-mingw32- \
  --enable-version3 \
  --enable-shared \
  --disable-static \
  --disable-debug \
  --enable-stripping \
  --disable-programs \
  --disable-doc \
  --disable-avdevice \
  --disable-avfilter \
  --disable-swresample \
  --disable-autodetect \
  --disable-everything \
  --enable-w32threads \
  --enable-d3d11va \
  --enable-schannel \
  --enable-demuxer=mov,matroska \
  --enable-decoder=h264,hevc,vp8,vp9,av1 \
  --enable-parser=h264,hevc,vp8,vp9,av1 \
  --enable-bsf=h264_mp4toannexb,hevc_mp4toannexb,extract_extradata,av1_frame_merge,av1_metadata \
  --enable-hwaccel=h264_d3d11va,h264_d3d11va2,hevc_d3d11va,hevc_d3d11va2,vp9_d3d11va,vp9_d3d11va2,av1_d3d11va,av1_d3d11va2 \
  --enable-protocol=file,http,https,tcp,tls \
  --extra-cflags="-O2" \
  --extra-ldflags="-static-libgcc"

make -j"$(nproc)"
make install

mkdir -p "$OUTPUT_DIR"
rm -f "$OUTPUT_DIR"/*.dll
cp "$WORK_DIR/install/bin/"*.dll "$OUTPUT_DIR/"

echo "=== 编译完成：$OUTPUT_DIR ==="
ls -lh "$OUTPUT_DIR"/*.dll
