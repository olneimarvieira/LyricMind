#!/usr/bin/env python3
"""Compara modelos do Deepgram (nova-3, nova-2, whisper-large) no mesmo trecho de áudio."""

from __future__ import annotations

import argparse
import json
import os
import ssl
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from agente_multimidia.discovery import parse_lyrics_file  # noqa: E402
from agente_multimidia.text_utils import unique_keyterms  # noqa: E402

DEFAULT_LYRICS = ROOT / "data/examples/exemplo_louvor.txt"


def _load_dotenv() -> None:
    env_path = ROOT / ".env"
    if not env_path.exists():
        return
    for raw in env_path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        os.environ.setdefault(k.strip(), v.strip().strip('"').strip("'"))


def _ssl_context() -> ssl.SSLContext:
    cafile = os.getenv("SSL_CERT_FILE")
    if not cafile and Path("/etc/ssl/cert.pem").exists():
        cafile = "/etc/ssl/cert.pem"
    return ssl.create_default_context(cafile=cafile)


def run_variant(
    name: str,
    params: list[tuple[str, str]],
    audio_bytes: bytes,
    api_key: str,
    probes: list[str],
    singing_start_sec: float,
    out_dir: Path | None,
) -> dict:
    url = f"https://api.deepgram.com/v1/listen?{urllib.parse.urlencode(params)}"
    req = urllib.request.Request(
        url,
        data=audio_bytes,
        headers={"Authorization": f"Token {api_key}", "Content-Type": "audio/wav"},
        method="POST",
    )
    t0 = time.monotonic()
    try:
        with urllib.request.urlopen(req, timeout=180, context=_ssl_context()) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        elapsed = time.monotonic() - t0
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", errors="replace")
        return {"name": name, "error": f"HTTP {exc.code}: {body[:250]}"}
    except urllib.error.URLError as exc:
        return {"name": name, "error": f"URLError: {exc}"}

    if out_dir is not None:
        out_dir.mkdir(parents=True, exist_ok=True)
        out_file = out_dir / f"cmp_{name}.json"
        out_file.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")

    alt = data["results"]["channels"][0]["alternatives"][0]
    transcript = str(alt.get("transcript") or "").strip()
    words = alt.get("words") or []
    lower = transcript.lower()
    hits = [p for p in probes if p in lower]
    singing_words = [w for w in words if float(w.get("start", 0.0)) >= singing_start_sec]

    return {
        "name": name,
        "elapsed_s": round(elapsed, 2),
        "total_words": len(words),
        "words_in_singing_window": len(singing_words),
        "probe_hits": hits,
        "probe_score": f"{len(hits)}/{len(probes)}" if probes else "n/a",
        "singing_excerpt": " ".join(str(w.get("word", "")) for w in singing_words[:60]),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Compara modelos Deepgram em um arquivo WAV 16 kHz mono.")
    parser.add_argument("--audio", type=Path, required=True, help="Caminho do arquivo WAV 16 kHz mono.")
    parser.add_argument("--lyrics", type=Path, default=DEFAULT_LYRICS, help="Arquivo de letra para extrair keyterms.")
    parser.add_argument("--probes", default="", help="Palavras-alvo separadas por vírgula (vazio = usa termos da letra).")
    parser.add_argument("--singing-start", type=float, default=0.0, help="Início da janela de canto em segundos.")
    parser.add_argument("--out-dir", type=Path, default=None, help="Opcional: diretório para salvar JSONs de saída.")
    args = parser.parse_args()

    _load_dotenv()
    api_key = os.getenv("DEEPGRAM_API_KEY", "").strip()
    if not api_key:
        print("DEEPGRAM_API_KEY ausente.", file=sys.stderr)
        return 1

    song = parse_lyrics_file(args.lyrics)
    terms = unique_keyterms((s.text for s in song.slides), limit=50)
    probes = [p.strip().lower() for p in args.probes.split(",") if p.strip()] or [t.lower() for t in terms[:10]]
    audio_bytes = args.audio.read_bytes()

    base = [("language", "pt-BR"), ("punctuate", "true"), ("smart_format", "false")]
    variants = [
        ("nova3_keyterms", [("model", "nova-3")] + base + [("keyterm", t) for t in terms]),
        ("nova2_base", [("model", "nova-2")] + base),
        ("nova2_keywords", [("model", "nova-2")] + base + [("keywords", f"{t}:2") for t in terms[:25]]),
        ("whisper_large", [("model", "whisper-large"), ("language", "pt"), ("punctuate", "true")]),
    ]

    results = []
    for name, params in variants:
        print(f"==> Rodando {name}...", flush=True)
        res = run_variant(name, params, audio_bytes, api_key, probes, args.singing_start, args.out_dir)
        results.append(res)
        print(json.dumps(res, ensure_ascii=False, indent=2), flush=True)

    if args.out_dir is not None:
        summary_path = args.out_dir / "cmp_summary.json"
        summary_path.write_text(json.dumps(results, ensure_ascii=False, indent=2), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
