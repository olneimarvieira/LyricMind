from __future__ import annotations

from dataclasses import dataclass, field
from typing import Literal, Optional

ActionKind = Literal["HOLD", "ADVANCE", "JUMP"]


@dataclass(frozen=True)
class Slide:
    """Representa um único slide de uma letra."""

    index: int
    text: str
    section: Optional[str] = None

    @property
    def is_chorus_like(self) -> bool:
        if not self.section:
            return False
        label = self.section.lower()
        return any(tag in label for tag in ("refrao", "refrão", "chorus", "ponte", "bridge", "coro"))


@dataclass(frozen=True)
class Song:
    """Representa uma música completa composta por slides ordenados."""

    id: str
    title: str
    artist: str = ""
    slides: tuple[Slide, ...] = field(default_factory=tuple)

    @property
    def full_text(self) -> str:
        return "\n".join(slide.text for slide in self.slides)


@dataclass(frozen=True)
class TranscriptChunk:
    """Trecho parcial ou final retornado pelo STT em streaming."""

    text: str
    timestamp: float
    is_final: bool = False
    confidence: float = 1.0


@dataclass(frozen=True)
class AlignmentDecision:
    """Decisão produzida pelo alinhador para o slide em exibição."""

    action: ActionKind
    current_index: int
    target_index: int
    confidence: float
    reason: str
    scores: dict[int, float] = field(default_factory=dict)


@dataclass(frozen=True)
class MatchCandidate:
    """Candidato retornado pela identificação local de louvor (P1)."""

    song: Song
    score: float
    matched_slide_index: int
