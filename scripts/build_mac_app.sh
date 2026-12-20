#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
APP_NAME="LyricMind"
ICON_SRC="$ROOT_DIR/src/AgenteMultimidia.Desktop/Assets/app-icon-dock.png"
BIN_DIR="$ROOT_DIR/src/AgenteMultimidia.Desktop/bin/Debug/net10.0"
APP_DIR="$ROOT_DIR/dist/${APP_NAME}.app"
ICONSET_DIR="/tmp/${APP_NAME}.iconset"

if [[ ! -f "$ICON_SRC" ]]; then
  echo "Ícone não encontrado em: $ICON_SRC" >&2
  exit 1
fi

if [[ ! -f "$BIN_DIR/AgenteMultimidia.Desktop" ]]; then
  echo "Binário não encontrado em: $BIN_DIR (rode dotnet build antes)." >&2
  exit 1
fi

rm -rf "$ICONSET_DIR" "$APP_DIR"
mkdir -p "$ICONSET_DIR" "$APP_DIR/Contents/MacOS" "$APP_DIR/Contents/Resources"

# Gera tamanhos PNG e empacota em .icns (formato nativo PNG-in-ICNS do macOS)
sips -s format png -z 128 128   "$ICON_SRC" --out "$ICONSET_DIR/ic07.png" >/dev/null
sips -s format png -z 256 256   "$ICON_SRC" --out "$ICONSET_DIR/ic08.png" >/dev/null
sips -s format png -z 512 512   "$ICON_SRC" --out "$ICONSET_DIR/ic09.png" >/dev/null
sips -s format png -z 1024 1024 "$ICON_SRC" --out "$ICONSET_DIR/ic10.png" >/dev/null

/usr/local/bin/python3.13 - "$ICONSET_DIR" "$APP_DIR/Contents/Resources/AppIcon.icns" <<'PY'
import struct, sys
from pathlib import Path

src_dir = Path(sys.argv[1])
out_path = Path(sys.argv[2])
chunks = []
for tag in (b"ic07", b"ic08", b"ic09", b"ic10"):
    data = (src_dir / f"{tag.decode()}.png").read_bytes()
    chunks.append(tag + struct.pack(">I", 8 + len(data)) + data)
body = b"".join(chunks)
out_path.write_bytes(b"icns" + struct.pack(">I", 8 + len(body)) + body)
PY
rm -rf "$ICONSET_DIR"

# Copia build atual para dentro do bundle .app
cp -R "$BIN_DIR"/* "$APP_DIR/Contents/MacOS/"

cat > "$APP_DIR/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>
  <string>LyricMind</string>
  <key>CFBundleDisplayName</key>
  <string>LyricMind</string>
  <key>CFBundleIdentifier</key>
  <string>com.lyricmind.desktop</string>
  <key>CFBundleVersion</key>
  <string>0.1.0</string>
  <key>CFBundleShortVersionString</key>
  <string>0.1.0</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleExecutable</key>
  <string>AgenteMultimidia.Desktop</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>NSMicrophoneUsageDescription</key>
  <string>O LyricMind usa o microfone ou entrada de áudio para transcrever louvores e versículos em tempo real.</string>
</dict>
</plist>
PLIST

# Assinatura ad-hoc para o macOS reconhecer a identidade do bundle ao pedir permissão de Microfone
codesign --force --deep --sign - "$APP_DIR" >/dev/null 2>&1 || true

echo "Bundle criado com sucesso: $APP_DIR"
