#!/usr/bin/env python3
"""Teste da Fase 0: envia um trecho WAV para o Deepgram Nova-3 e salva a transcrição.

Uso:
    DEEPGRAM_API_KEY=... python3 scripts/test_deepgram.py caminho/para/audio_16k_mono.wav

Opcionalmente aceita `--lyrics caminho.txt` para enviar palavras da letra como `keyterm`.
"""

from __future__ import annotations

import argparse
import json
import os
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from agente_multimidia.discovery import parse_lyrics_file  # noqa: E402
from agente_multimidia.text_utils import unique_keyterms  # noqa: E402


def _load_dotenv_if_present() -> None:
    env_path = ROOT / ".env"
    if not env_path.exists():
        return
    for raw in env_path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        os.environ.setdefault(key.strip(), value.strip().strip('"').strip("'"))


def _ssl_context() -> ssl.SSLContext:
    cafile = os.getenv("SSL_CERT_FILE")
    if not cafile and Path("/etc/ssl/cert.pem").exists():
        cafile = "/etc/ssl/cert.pem"
    return ssl.create_default_context(cafile=cafile)


def transcribe_file(
    audio_path: Path,
    api_key: str,
    model: str = "nova-3",
    language: str = "pt-BR",
    keyterms: list[str] | None = None,
) -> dict:
    params: list[tuple[str, str]] = [
        ("model", model),
        ("language", language),
        ("utterances", "true"),
        ("utt_split", "0.8"),
        ("smart_format", "false"),
        ("punctuate", "true"),
    ]
    for term in (keyterms or [])[:80]:
        params.append(("keyterm", term))

    url = f"https://api.deepgram.com/v1/listen?{urllib.parse.urlencode(params)}"
    content_type = "audio/wav" if audio_path.suffix.lower() == ".wav" else "audio/mp4"
    data = audio_path.read_bytes()

    req = urllib.request.Request(
        url,
        data=data,
        headers={
            "Authorization": f"Token {api_key}",
            "Content-Type": content_type,
        },
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=120, context=_ssl_context()) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode("utf-8", errors="replace")
        raise SystemExit(f"Erro HTTP {exc.code} do Deepgram: {detail}") from exc
    except urllib.error.URLError as exc:
        raise SystemExit(f"Erro de rede ao acessar Deepgram: {exc}") from exc


def main() -> int:
    _load_dotenv_if_present()
    parser = argparse.ArgumentParser(description="Testa transcrição Deepgram Nova-3 em um arquivo de áudio.")
    parser.add_argument("audio", type=Path, help="Caminho para .wav ou .m4a.")
    parser.add_argument("--lyrics", nargs="*", type=Path, default=[], help="Letras .txt para enviar como keyterms.")
    parser.add_argument("--model", default=os.getenv("DEEPGRAM_MODEL", "nova-3"))
    parser.add_argument("--language", default=os.getenv("DEEPGRAM_LANGUAGE", "pt-BR"))
    parser.add_argument("--offset-seconds", type=float, default=0.0, help="Deslocamento inicial (ex.: 210 para 03:30).")
    parser.add_argument("--out", type=Path, default=None, help="Salvar JSON bruto retornado pelo Deepgram.")
    args = parser.parse_args()

    api_key = os.getenv("DEEPGRAM_API_KEY", "").strip()
    if not api_key or api_key == "sua_chave_deepgram":
        print("Erro: defina DEEPGRAM_API_KEY no ambiente ou no arquivo .env.", file=sys.stderr)
        print("Crie uma conta grátis (US$ 200 sem cartão) em: https://console.deepgram.com/signup", file=sys.stderr)
        return 1

    keyterms: list[str] = []
    for lyrics_path in args.lyrics:
        song = parse_lyrics_file(lyrics_path)
        keyterms.extend(slide.text for slide in song.slides)
    terms = unique_keyterms(keyterms, limit=80) if keyterms else []

    size_mb = args.audio.stat().st_size / (1024 * 1024)
    print(f"Enviando {args.audio.name} ({size_mb:.1f} MB) | model={args.model} | keyterms={len(terms)}...")
    result = transcribe_file(args.audio, api_key=api_key, model=args.model, language=args.language, keyterms=terms)

    out_path = args.out or args.audio.with_suffix(".deepgram.json")
    out_path.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"JSON salvo em: {out_path}\n")

    utterances = result.get("results", {}).get("utterances", [])
    for utt in utterances:
        start = float(utt.get("start", 0.0)) + args.offset_seconds
        mm, ss = divmod(int(start), 60)
        conf = float(utt.get("confidence", 0.0))
        text = str(utt.get("transcript") or "").strip()
        print(f"{mm:02d}:{ss:02d} (conf={conf:.2f}) | {text}")

    if not utterances:
        alt = result.get("results", {}).get("channels", [{}])[0].get("alternatives", [{}])[0]
        print(alt.get("transcript", "(vazio)"))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
