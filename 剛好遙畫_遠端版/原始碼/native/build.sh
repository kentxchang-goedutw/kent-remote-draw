#!/bin/bash
# 產生直接連線用的 libdatachannel(MPL-2.0),內含 OpenSSL(Apache-2.0)。
# Mac:需要 Xcode 命令列工具與 CMake。Windows:在 Git Bash 執行,需要 Visual Studio、CMake 與 OpenSSL(slproweb.com 的完整版 Win64 OpenSSL)。
set -euo pipefail
cd "$(dirname "$0")"
OUT="$PWD"; WORK="${WORK:-$(mktemp -d)}"
VERSION=v0.25.0; OPENSSL=openssl-3.5.4
git clone -q --depth 1 -b $VERSION --recurse-submodules --shallow-submodules https://github.com/paullouisageneau/libdatachannel "$WORK/ldc"
FLAGS=(-DCMAKE_BUILD_TYPE=Release -DNO_MEDIA=ON -DNO_WEBSOCKET=ON -DNO_EXAMPLES=ON -DNO_TESTS=ON -DOPENSSL_USE_STATIC_LIBS=ON)

if [[ "$(uname)" == Darwin ]]; then
  export MACOSX_DEPLOYMENT_TARGET=14.0
  git clone -q --depth 1 -b $OPENSSL https://github.com/openssl/openssl "$WORK/openssl"
  build() {
    local arch=$1 name=$2 cmake_arch=$3
    mkdir -p "$WORK/ssl-$arch" "$OUT/$name"
    (cd "$WORK/ssl-$arch" && ../openssl/Configure "darwin64-$cmake_arch-cc" no-shared no-tests no-apps no-docs --prefix="$WORK/install-$arch" --openssldir=/etc/ssl >/dev/null && make -s -j4 >/dev/null && make -s install_dev >/dev/null)
    cmake -S "$WORK/ldc" -B "$WORK/ldc-$arch" "${FLAGS[@]}" -DCMAKE_OSX_ARCHITECTURES="$cmake_arch" -DCMAKE_OSX_DEPLOYMENT_TARGET=14.0 -DOPENSSL_ROOT_DIR="$WORK/install-$arch" >/dev/null
    cmake --build "$WORK/ldc-$arch" -j4 >/dev/null
    cp -L "$WORK/ldc-$arch/libdatachannel.dylib" "$OUT/$name/libdatachannel.dylib"
    install_name_tool -id @rpath/libdatachannel.dylib "$OUT/$name/libdatachannel.dylib"
    strip -x "$OUT/$name/libdatachannel.dylib"
    codesign --force --sign - "$OUT/$name/libdatachannel.dylib"
    otool -L "$OUT/$name/libdatachannel.dylib"
  }
  build arm64 osx-arm64 arm64
  build x64 osx-x64 x86_64
else
  cmake -S "$WORK/ldc" -B "$WORK/ldc-win" -A x64 "${FLAGS[@]}" -DCMAKE_POLICY_DEFAULT_CMP0091=NEW -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded \
    -DOPENSSL_MSVC_STATIC_RT=ON -DOPENSSL_ROOT_DIR="${OPENSSL_ROOT_DIR:-C:/Program Files/OpenSSL}"
  cmake --build "$WORK/ldc-win" --config Release --target datachannel -- -m -v:m
  mkdir -p "$OUT/win-x64"
  cp "$WORK/ldc-win/Release/datachannel.dll" "$OUT/win-x64/"
fi
