#!/bin/bash
# 在 Mac 上打包「剛好遙畫遠端版.app」。需要 .NET 10 SDK。
# 有 Apple 開發者憑證時，可以先設定 SIGN="Developer ID Application: …"；沒有的話使用臨時簽章。
set -euo pipefail
cd "$(dirname "$0")"
NAME="剛好遙畫遠端版"; OUT=dist; SIGN="${SIGN:--}"
rm -rf "$OUT"; mkdir -p "$OUT/app.iconset"
for s in 16 32 128 256 512; do
  sips -z $s $s assets/icon-1024.png --out "$OUT/app.iconset/icon_${s}x${s}.png" >/dev/null
  sips -z $((s*2)) $((s*2)) assets/icon-1024.png --out "$OUT/app.iconset/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$OUT/app.iconset" -o "$OUT/app.icns"
[ -f ../native/osx-arm64/libdatachannel.dylib ] || bash ../native/build.sh
for arch in arm64 x64; do
  [ $arch = arm64 ] && label="Apple晶片" || label="Intel"
  app="$OUT/$arch/$NAME.app"
  dotnet publish RemoteDrawDirect.csproj -c Release -r osx-$arch -o "$OUT/bin-$arch" --nologo -v q
  mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
  cp "$OUT/bin-$arch/RemoteDrawDirect" "$OUT/bin-$arch/"*.dylib "$app/Contents/MacOS/"
  cp Info.plist "$app/Contents/"; cp "$OUT/app.icns" "$app/Contents/Resources/"
  chmod +x "$app/Contents/MacOS/RemoteDrawDirect"
  for f in "$app/Contents/MacOS/"*.dylib; do codesign --force --sign "$SIGN" "$f"; done
  codesign --force --options runtime --entitlements RemoteDrawDirect.entitlements --sign "$SIGN" "$app"
  codesign --verify --strict --deep "$app"
  ditto -c -k --norsrc --keepParent "$app" "$OUT/${NAME}_Mac_$label.zip"
done
ls -lh "$OUT"/*.zip
