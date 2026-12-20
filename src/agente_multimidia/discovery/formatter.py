from __future__ import annotations

import re
from pathlib import Path
from typing import Callable, Optional

from agente_multimidia.models import Slide, Song

_SECTION_HEADER_RE = re.compile(r"^\s*\[([^\]]+)\]\s*$")


def format_lyrics_to_slides(
    raw_lyrics: str,
    max_lines_per_slide: int = 4,
    llm_cleaner: Optional[Callable[[str], str]] = None,
) -> tuple[Slide, ...]:
    """Converte uma letra bruta em slides numerados (P1).

    Respeita blocos separados por linha em branco e cabeçalhos no formato `[Refrão]`.
    Se um `llm_cleaner` for fornecido, é executado uma única vez antes da quebra.
    """
    text = llm_cleaner(raw_lyrics) if llm_cleaner is not None else raw_lyrics
    slides: list[Slide] = []
    current_section: Optional[str] = None
    buffer: list[str] = []

    def flush() -> None:
        nonlocal buffer
        if not buffer:
            return
        for start in range(0, len(buffer), max_lines_per_slide):
            chunk = buffer[start : start + max_lines_per_slide]
            slides.append(
                Slide(
                    index=len(slides),
                    text="\n".join(chunk),
                    section=current_section,
                )
            )
        buffer = []

    for raw_line in text.splitlines():
        line = raw_line.strip()
        if not line:
            flush()
            continue
        header_match = _SECTION_HEADER_RE.match(line)
        if header_match:
            flush()
            current_section = header_match.group(1).strip()
            continue
        buffer.append(line)

    flush()
    return tuple(slides)


def parse_lyrics_file(path: str | Path, song_id: str = "local", title: Optional[str] = None) -> Song:
    """Carrega um arquivo `.txt` de letra e retorna um `Song` pronto para o alinhador."""
    file_path = Path(path)
    raw = file_path.read_text(encoding="utf-8")
    slides = format_lyrics_to_slides(raw)
    return Song(
        id=song_id,
        title=title or file_path.stem.replace("_", " ").title(),
        slides=slides,
    )
