#!/usr/bin/env python3
"""Mede latência real de janelas curtas (padrão 4s) no Deepgram whisper-large com HTTP keep-alive."""

from __future__ import annotations

import argparse
import http.client
import io
import json
import os
import ssl
import statistics
import sys
import time
import urllib.parse
import wave
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_WINDOWS = "0:4,4:4,8:4,12:4"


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


def parse_windows(spec: str) -> list[tuple[float, float]]:
    windows: list[tuple[float, float]] = []
    for part in spec.split(","):
        part = part.strip()
        if not part:
            continue
        start_s, dur_s = part.split(":", 1)
        windows.append((float(start_s), float(dur_s)))
    return windows


def slice_wav_bytes(path: Path, start_s: float, duration_s: float) -> bytes:
    with wave.open(str(path), "rb") as src:
        sr = src.getframerate()
        total = src.getnframes()
        pos = min(int(start_s * sr), total)
        src.setpos(pos)
        frames = src.readframes(min(int(duration_s * sr), total - pos))
        buf = io.BytesIO()
        with wave.open(buf, "wb") as dst:
            dst.setparams(src.getparams())
            dst.writeframes(frames)
        return buf.getvalue()


def main() -> int:
    parser = argparse.ArgumentParser(description="Benchmark de janelas curtas no Deepgram whisper-large.")
    parser.add_argument("--audio", type=Path, required=True, help="Caminho do arquivo WAV 16 kHz mono.")
    parser.add_argument("--windows", default=DEFAULT_WINDOWS, help="Janelas start:dur separadas por vírgula (ex.: 0:4,4:4).")
    parser.add_argument("--out", type=Path, default=None, help="Opcional: caminho para salvar o JSON de resultados.")
    args = parser.parse_args()

    _load_dotenv()
    api_key = os.getenv("DEEPGRAM_API_KEY", "").strip()
    if not api_key:
        print("DEEPGRAM_API_KEY ausente.", file=sys.stderr)
        return 1

    windows = parse_windows(args.windows)
    params = urllib.parse.urlencode(
        [("model", "whisper-large"), ("language", "pt"), ("punctuate", "false")]
    )
    path_query = f"/v1/listen?{params}"
    headers = {
        "Authorization": f"Token {api_key}",
        "Content-Type": "audio/wav",
        "Connection": "keep-alive",
    }

    conn = http.client.HTTPSConnection("api.deepgram.com", 443, timeout=60, context=_ssl_context())
    latencies_ms: list[float] = []
    rows = []

    try:
        for i, (start_local, dur) in enumerate(windows, 1):
            wav_bytes = slice_wav_bytes(args.audio, start_local, dur)
            t0 = time.monotonic()
            conn.request("POST", path_query, body=wav_bytes, headers=headers)
            resp = conn.getresponse()
            raw = resp.read().decode("utf-8", errors="replace")
            dt_ms = (time.monotonic() - t0) * 1000.0

            if resp.status != 200:
                print(f"[{i}] HTTP {resp.status}: {raw[:200]}")
                continue

            data = json.loads(raw)
            text = str(data["results"]["channels"][0]["alternatives"][0].get("transcript") or "").strip()
            mm, ss = divmod(int(start_local), 60)
            latencies_ms.append(dt_ms)
            rows.append({"window": f"{mm:02d}:{ss:02d}", "latency_ms": round(dt_ms, 1), "text": text})
            print(f"[{i}] {mm:02d}:{ss:02d} ({dur:g}s) | {dt_ms:6.0f} ms | \"{text}\"", flush=True)
    finally:
        conn.close()

    if latencies_ms:
        warm = latencies_ms[1:] if len(latencies_ms) > 1 else latencies_ms
        print("-" * 60)
        print(f"Todas ({len(latencies_ms)}): min={min(latencies_ms):.0f} ms | med={statistics.median(latencies_ms):.0f} ms | max={max(latencies_ms):.0f} ms")
        print(f"Sem cold-start ({len(warm)}): min={min(warm):.0f} ms | med={statistics.median(warm):.0f} ms | max={max(warm):.0f} ms")
        if args.out is not None:
            args.out.parent.mkdir(parents=True, exist_ok=True)
            args.out.write_text(json.dumps(rows, ensure_ascii=False, indent=2), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
