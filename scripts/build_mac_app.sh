#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
APP_NAME="LyricMind"
BUNDLE_ID="com.lyricmind.desktop"
ICON_SRC="$ROOT_DIR/src/AgenteMultimidia.Desktop/Assets/app-icon-dock.png"
BIN_DIR="$ROOT_DIR/src/AgenteMultimidia.Desktop/bin/Debug/net10.0"
SIGN_IDENTITY="LyricMind Local Signing"
# --install grava em /Applications: fora de Documentos, o macOS não pede acesso a essa pasta.
if [[ "${1:-}" == "--install" ]]; then
  APP_DIR="/Applications/${APP_NAME}.app"
else
  APP_DIR="${1:-$ROOT_DIR/dist/${APP_NAME}.app}"
fi
STAGE_DIR="/tmp/${APP_NAME}.stage.$$"
STAGE_APP="$STAGE_DIR/${APP_NAME}.app"
ICONSET_DIR="/tmp/${APP_NAME}.iconset.$$"

trap 'rm -rf "$ICONSET_DIR" "$STAGE_DIR"' EXIT

if [[ ! -f "$ICON_SRC" ]]; then
  echo "Ícone não encontrado em: $ICON_SRC" >&2
  exit 1
fi

if [[ ! -f "$BIN_DIR/AgenteMultimidia.Desktop" ]]; then
  echo "Binário não encontrado em: $BIN_DIR (rode dotnet build antes)." >&2
  exit 1
fi

rm -rf "$ICONSET_DIR" "$STAGE_DIR"
mkdir -p "$ICONSET_DIR" "$STAGE_APP/Contents/MacOS" "$STAGE_APP/Contents/Resources"

# Gera tamanhos PNG e empacota em .icns (formato nativo PNG-in-ICNS do macOS)
sips -s format png -z 128 128   "$ICON_SRC" --out "$ICONSET_DIR/ic07.png" >/dev/null
sips -s format png -z 256 256   "$ICON_SRC" --out "$ICONSET_DIR/ic08.png" >/dev/null
sips -s format png -z 512 512   "$ICON_SRC" --out "$ICONSET_DIR/ic09.png" >/dev/null
sips -s format png -z 1024 1024 "$ICON_SRC" --out "$ICONSET_DIR/ic10.png" >/dev/null

PYTHON_BIN="${PYTHON_BIN:-$(command -v python3 || echo /usr/local/bin/python3.13)}"
"$PYTHON_BIN" - "$ICONSET_DIR" "$STAGE_APP/Contents/Resources/AppIcon.icns" <<'PY'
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

# Monta e assina em /tmp (fora de diretórios sincronizados pelo iCloud/File Provider,
# onde FinderInfo/fpfs#P impedem o codesign) mantendo apenas runtimes nativos do macOS
for entry in "$BIN_DIR"/*; do
  name="$(basename "$entry")"
  if [[ "$name" == "runtimes" ]]; then
    continue
  fi
  cp -RX "$entry" "$STAGE_APP/Contents/MacOS/"
done

if [[ -d "$BIN_DIR/runtimes" ]]; then
  mkdir -p "$STAGE_APP/Contents/MacOS/runtimes"
  for rid in osx osx-arm64 osx-x64 macos-arm64 macos-x64; do
    if [[ -d "$BIN_DIR/runtimes/$rid" ]]; then
      cp -RX "$BIN_DIR/runtimes/$rid" "$STAGE_APP/Contents/MacOS/runtimes/"
    fi
  done
fi

cat > "$STAGE_APP/Contents/Info.plist" <<'PLIST'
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
  <key>NSLocalNetworkUsageDescription</key>
  <string>O LyricMind acessa a rede local para se conectar ao Holyrics API Server no computador da cabine.</string>
</dict>
</plist>
PLIST

xattr -cr "$STAGE_APP"
# Preferência: certificado da Apple (o Keychain reconhece a equipe e não pede a senha a cada build);
# depois, o certificado local (mantém microfone e rede local, mas o Keychain pede a senha uma vez por build).
SIGN_HASH="$(security find-identity -v -p codesigning | awk '/"Apple Development: / { print $2; exit }')"
if [[ -z "$SIGN_HASH" ]]; then
  SIGN_HASH="$(security find-identity -p codesigning | awk -v name="\"$SIGN_IDENTITY\"" 'index($0, name) { print $2; exit }')"
fi
if [[ -z "$SIGN_HASH" ]]; then
  echo "Aviso: sem certificado local, o macOS pedirá as permissões a cada compilação (rode scripts/setup_mac_signing.sh)." >&2
  SIGN_HASH="-"
fi
codesign --force --deep --sign "$SIGN_HASH" --identifier "$BUNDLE_ID" "$STAGE_APP"
codesign --verify --deep --strict "$STAGE_APP"

mkdir -p "$(dirname "$APP_DIR")"
rm -rf "$APP_DIR"
mv "$STAGE_APP" "$APP_DIR"
codesign --verify --deep --strict "$APP_DIR"

SIGN_INFO="$(codesign -dv --verbose=2 "$APP_DIR" 2>&1)"
if ! grep -q "Identifier=${BUNDLE_ID}" <<<"$SIGN_INFO" || grep -q "Info.plist=not bound" <<<"$SIGN_INFO"; then
  echo "Falha na verificação de assinatura/identidade do bundle:" >&2
  echo "$SIGN_INFO" >&2
  exit 1
fi

grep -m1 -E "^Authority=|^Signature=adhoc" <<<"$SIGN_INFO" || true
echo "Bundle criado e assinado com sucesso: $APP_DIR ($BUNDLE_ID)"
