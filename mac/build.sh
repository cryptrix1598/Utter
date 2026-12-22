#!/bin/bash
# Builds dist/Utter.app (universal: Apple silicon + Intel) and dist/Utter-mac.zip.
# Needs Xcode's command line tools and cmake. whisper.cpp is fetched and built with Metal.
set -euo pipefail
cd "$(dirname "$0")"
WHISPER_TAG="${WHISPER_TAG:-v1.7.6}"
B=build; D=dist
mkdir -p $B $D
if [ ! -d $B/whisper.cpp ]; then git clone --depth 1 --branch "$WHISPER_TAG" https://github.com/ggml-org/whisper.cpp $B/whisper.cpp; fi
cmake -S $B/whisper.cpp -B $B/wbuild -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF \
  -DGGML_METAL=ON -DGGML_METAL_EMBED_LIBRARY=ON -DGGML_BLAS=ON -DGGML_NATIVE=OFF \
  -DWHISPER_BUILD_EXAMPLES=OFF -DWHISPER_BUILD_TESTS=OFF -DWHISPER_BUILD_SERVER=OFF \
  -DCMAKE_OSX_ARCHITECTURES="arm64;x86_64" -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0 >/dev/null
cmake --build $B/wbuild --config Release -j 8 >/dev/null
LIBS=$(find $B/wbuild -name '*.a' | tr '\n' ' ')
INC="-I $B/whisper.cpp/include -I $B/whisper.cpp/ggml/include"
FW="-framework AppKit -framework SwiftUI -framework AVFoundation -framework ScreenCaptureKit -framework CoreAudio -framework AudioToolbox -framework CoreMedia -framework Accelerate -framework Metal -framework MetalKit -framework Foundation -framework ServiceManagement -framework ApplicationServices -framework Carbon -framework CryptoKit -framework Network -lc++"
for arch in arm64 x86_64; do
  swiftc -O -target $arch-apple-macos13.0 -import-objc-header Sources/Bridging.h $INC Sources/*.swift $LIBS $FW -o $B/Utter-$arch
done
APP=$D/Utter.app
rm -rf $APP; mkdir -p $APP/Contents/MacOS $APP/Contents/Resources
lipo -create $B/Utter-arm64 $B/Utter-x86_64 -output $APP/Contents/MacOS/Utter
cp Info.plist $APP/Contents/Info.plist
codesign --force --deep --sign - $APP
(cd $D && rm -f Utter-mac.zip && ditto -c -k --keepParent Utter.app Utter-mac.zip)
echo "Built $APP ($(du -sh $APP | cut -f1))"
