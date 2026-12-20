#!/usr/bin/env python3
"""Simula o SlideTracker passo a passo sobre uma transcrição JSON (formato Deepgram/Whisper).

Uso:
    PYTHONPATH=src python3 scripts/simular_domingo.py --json caminho/transcricao.json --lyrics data/examples/exemplo_louvor.txt
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from agente_multimidia.aligner import SlideTracker  # noqa: E402
from agente_multimidia.config import AlignerConfig  # noqa: E402
from agente_multimidia.discovery import parse_lyrics_file  # noqa: E402
from agente_multimidia.models import TranscriptChunk  # noqa: E402


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Roda o SlideTracker sobre um arquivo JSON de transcrição com timestamps de palavras."
    )
    parser.add_argument(
        "--json",
        type=Path,
        required=True,
        help="Arquivo JSON de transcrição (com results.channels[0].alternatives[0].words).",
    )
    parser.add_argument(
        "--lyrics",
        type=Path,
        default=ROOT / "data/examples/exemplo_louvor.txt",
        help="Arquivo de letra estruturada por slides (padrão: data/examples/exemplo_louvor.txt).",
    )
    parser.add_argument(
        "--start-seconds",
        type=float,
        default=0.0,
        help="Ignora palavras anteriores a este instante (segundos no áudio).",
    )
    parser.add_argument(
        "--chunk-seconds",
        type=float,
        default=1.5,
        help="Agrupa palavras em janelas de N segundos (padrão: 1.5).",
    )
    parser.add_argument(
        "--delay",
        type=float,
        default=0.0,
        help="Pausa entre linhas (ex.: 0.3 para assistir em tempo mais lento).",
    )
    args = parser.parse_args()

    song = parse_lyrics_file(args.lyrics)
    data = json.loads(args.json.read_text(encoding="utf-8"))
    words = data["results"]["channels"][0]["alternatives"][0]["words"]

    chunks: list[tuple[float, str]] = []
    buf: list[str] = []
    t_start: float | None = None
    for w in words:
        s = float(w["start"])
        if s < args.start_seconds:
            continue
        if t_start is None:
            t_start = s
        if s - t_start >= args.chunk_seconds and buf:
            chunks.append((t_start, " ".join(buf)))
            buf, t_start = [], s
        buf.append(str(w["word"]))
    if buf and t_start is not None:
        chunks.append((t_start, " ".join(buf)))

    tracker = SlideTracker(song, config=AlignerConfig(cooldown_seconds=1.5))
    print(f"Música carregada: {song.title} ({len(song.slides)} slides)")
    for s in song.slides:
        first_line = s.text.splitlines()[0] if s.text else ""
        print(f"  [{s.index}] ({s.section or 'Slide'}) {first_line}")
    print("-" * 72)

    for ts, text in chunks:
        dec = tracker.process_chunk(TranscriptChunk(text=text, timestamp=ts))
        mm, ss = divmod(int(ts), 60)
        tag = dec.action.value.upper()
        print(f"[{mm:02d}:{ss:02d}] {tag:7s} slide={dec.target_index} conf={dec.confidence:.2f} | \"{text}\" -> {dec.reason}")
        if args.delay > 0:
            time.sleep(args.delay)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
