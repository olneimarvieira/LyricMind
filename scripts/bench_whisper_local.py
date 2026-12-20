#!/usr/bin/env python3
"""Benchmark do Whisper rodando 100% local no Apple Silicon via mlx-whisper.

Testa janelas curtas (padrão 4s) de um arquivo WAV 16 kHz mono informado via CLI,
com e sem `initial_prompt` (palavras da letra).
"""

from __future__ import annotations

import argparse
import json
import os
import re
import statistics
import time
import wave
from pathlib import Path

# Garante SSL válido ao baixar pesos do Hugging Face na primeira execução no Mac
if not os.getenv("SSL_CERT_FILE") and Path("/etc/ssl/cert.pem").exists():
    os.environ["SSL_CERT_FILE"] = "/etc/ssl/cert.pem"

import numpy as np  # noqa: E402
import mlx_whisper  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
MODEL_REPO = "mlx-community/whisper-large-v3-turbo-q4"
DEFAULT_LYRICS = ROOT / "data/examples/exemplo_louvor.txt"
DEFAULT_WINDOWS = "0:4,4:4,8:4,12:4"


def parse_windows(spec: str) -> list[tuple[float, float]]:
    windows: list[tuple[float, float]] = []
    for part in spec.split(","):
        part = part.strip()
        if not part:
            continue
        start_s, dur_s = part.split(":", 1)
        windows.append((float(start_s), float(dur_s)))
    return windows


def load_prompt(lyrics_path: Path | None) -> str | None:
    if lyrics_path is None or not lyrics_path.exists():
        return None
    raw = lyrics_path.read_text(encoding="utf-8")
    cleaned = re.sub(r"\[[^\]]+\]", " ", raw)
    words = cleaned.split()[:100]
    return " ".join(words) if words else None


def read_slice_array(audio_path: Path, start_s: float, duration_s: float) -> np.ndarray:
    """Lê WAV 16 kHz mono direto em float32 [-1, 1] sem depender de ffmpeg."""
    with wave.open(str(audio_path), "rb") as src:
        sr = src.getframerate()
        total = src.getnframes()
        pos = min(int(start_s * sr), total)
        src.setpos(pos)
        raw = src.readframes(min(int(duration_s * sr), total - pos))
    return np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0


def run_pass(label: str, model_repo: str, slices: list[tuple[str, np.ndarray]], prompt: str | None) -> dict:
    print(f"\n=== {label} ===", flush=True)
    latencies: list[float] = []
    rows = []
    for i, (ts_label, audio_arr) in enumerate(slices, 1):
        t0 = time.monotonic()
        res = mlx_whisper.transcribe(
            audio_arr,
            path_or_hf_repo=model_repo,
            language="pt",
            initial_prompt=prompt,
            condition_on_previous_text=False,
        )
        dt_ms = (time.monotonic() - t0) * 1000.0
        text = str(res.get("text") or "").strip()
        latencies.append(dt_ms)
        rows.append({"window": ts_label, "latency_ms": round(dt_ms, 1), "text": text})
        print(f"[{i}] {ts_label} | {dt_ms:6.0f} ms | \"{text}\"", flush=True)

    warm = latencies[1:] if len(latencies) > 1 else latencies
    summary = {
        "label": label,
        "min_ms": round(min(warm), 1),
        "median_ms": round(statistics.median(warm), 1),
        "max_ms": round(max(warm), 1),
        "cold_start_ms": round(latencies[0], 1),
        "rows": rows,
    }
    print(
        f"Sem cold-start: min={summary['min_ms']:.0f} ms | "
        f"med={summary['median_ms']:.0f} ms | max={summary['max_ms']:.0f} ms",
        flush=True,
    )
    return summary


def main() -> int:
    parser = argparse.ArgumentParser(description="Benchmark Whisper local via mlx-whisper.")
    parser.add_argument("--audio", type=Path, required=True, help="Caminho do arquivo WAV 16 kHz mono.")
    parser.add_argument("--lyrics", type=Path, default=DEFAULT_LYRICS, help="Arquivo de letra para initial_prompt.")
    parser.add_argument("--windows", default=DEFAULT_WINDOWS, help="Janelas start:dur separadas por vírgula (ex.: 0:4,4:4).")
    parser.add_argument("--model", default=MODEL_REPO, help="Repositório Hugging Face MLX.")
    parser.add_argument("--out", type=Path, default=None, help="Opcional: caminho para salvar o resumo JSON.")
    args = parser.parse_args()

    windows = parse_windows(args.windows)
    prompt = load_prompt(args.lyrics)

    print(f"Modelo: {args.model}", flush=True)
    slices: list[tuple[str, np.ndarray]] = []
    for start_local, dur in windows:
        mm, ss = divmod(int(start_local), 60)
        slices.append((f"{mm:02d}:{ss:02d} ({dur:g}s)", read_slice_array(args.audio, start_local, dur)))

    print("Carregando modelo (na 1ª execução baixa os pesos do Hugging Face)...", flush=True)
    t_load = time.monotonic()
    mlx_whisper.transcribe(slices[0][1], path_or_hf_repo=args.model, language="pt")
    print(f"Warmup concluído em {time.monotonic() - t_load:.1f}s.", flush=True)

    no_prompt = run_pass("Sem prompt (apenas áudio)", args.model, slices, prompt=None)
    with_prompt = run_pass("Com prompt (letra da música)", args.model, slices, prompt=prompt)

    if args.out is not None:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(
            json.dumps({"no_prompt": no_prompt, "with_prompt": with_prompt}, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
        print(f"\nResultado salvo em: {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
