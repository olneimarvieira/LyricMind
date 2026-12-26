#!/usr/bin/env bash
# Cria, uma única vez, um certificado local para assinar o LyricMind neste Mac.
# Com a mesma assinatura em toda compilação, o macOS mantém as permissões já concedidas ao app.
# Não serve para distribuir a outras pessoas (isso exige um Apple Developer ID).
set -euo pipefail

IDENTITY="LyricMind Local Signing"
KEYCHAIN="$HOME/Library/Keychains/login.keychain-db"

if security find-identity -p codesigning "$KEYCHAIN" | grep -q "\"$IDENTITY\""; then
  echo "O certificado \"$IDENTITY\" já existe."
  exit 0
fi

umask 077
WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

cat > "$WORK_DIR/cert.cnf" <<CONF
[req]
distinguished_name = dn
x509_extensions = ext
prompt = no
[dn]
CN = $IDENTITY
[ext]
basicConstraints = critical,CA:FALSE
keyUsage = critical,digitalSignature
extendedKeyUsage = critical,codeSigning
CONF

/usr/bin/openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -config "$WORK_DIR/cert.cnf" \
  -keyout "$WORK_DIR/key.pem" -out "$WORK_DIR/cert.pem" 2>/dev/null

# Chave não exportável e liberada apenas para o codesign.
security import "$WORK_DIR/cert.pem" -k "$KEYCHAIN" >/dev/null
security import "$WORK_DIR/key.pem" -k "$KEYCHAIN" -x -T /usr/bin/codesign >/dev/null

security find-identity -p codesigning "$KEYCHAIN" | grep -q "\"$IDENTITY\"" || {
  echo "O certificado foi importado, mas o macOS não o reconheceu para assinatura." >&2
  exit 1
}
echo "Certificado \"$IDENTITY\" criado no Keychain de login."
