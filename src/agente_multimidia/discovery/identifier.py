from __future__ import annotations

from typing import Sequence

from agente_multimidia.models import MatchCandidate, Song
from agente_multimidia.text_utils import partial_similarity, tokenize


class SongIdentifier:
    """Identifica um louvor a partir de um trecho transcrito (P1).

    Funciona sobre um catálogo local (ex.: retornado pelo Holyrics) sem depender
    de reconhecimento acústico tipo Shazam, que costuma falhar em versões ao vivo.
    """

    def __init__(self, catalog: Sequence[Song]) -> None:
        self.catalog = list(catalog)

    def identify(
        self,
        transcript: str,
        min_words: int = 3,
        min_score: float = 0.65,
        top_k: int = 3,
    ) -> list[MatchCandidate]:
        """Retorna os `top_k` louvores mais prováveis para o trecho informado."""
        if len(tokenize(transcript)) < min_words:
            return []

        candidates: list[MatchCandidate] = []
        for song in self.catalog:
            best_score = 0.0
            best_slide = 0
            for slide in song.slides:
                score = partial_similarity(transcript, slide.text)
                if score > best_score:
                    best_score = score
                    best_slide = slide.index
            if best_score >= min_score:
                candidates.append(
                    MatchCandidate(
                        song=song,
                        score=round(best_score, 4),
                        matched_slide_index=best_slide,
                    )
                )

        candidates.sort(key=lambda item: item.score, reverse=True)
        return candidates[:top_k]
