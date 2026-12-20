from __future__ import annotations

from collections import deque
from typing import Optional

from agente_multimidia.config import AlignerConfig
from agente_multimidia.models import AlignmentDecision, Song, TranscriptChunk
from agente_multimidia.text_utils import partial_similarity, similarity_ratio, tokenize


class SlideTracker:
    """Alinhador em tempo real para passagem automática de slides (P0).

    Estratégia:
    1. Mantém uma janela deslizante das últimas palavras transcritas.
    2. Verifica antecipação: se o fim da janela bate fortemente com as últimas
       palavras do slide atual, dispara ADVANCE para `current + 1` antes de o
       cantor iniciar a frase seguinte.
    3. Caso contrário, pontua todos os slides com viés para `current`, `current + 1`
       e seções repetíveis (refrão/ponte), exigindo confiança maior para pulos.
    4. Aplica cooldown para evitar trocas duplicadas em parciais instáveis e
       retorna HOLD quando a confiança cai (espontâneo, ministração ou instrumental).
    """

    def __init__(self, song: Song, config: Optional[AlignerConfig] = None, start_index: int = 0) -> None:
        if not song.slides:
            raise ValueError("A música precisa ter pelo menos um slide.")
        self.song = song
        self.config = config or AlignerConfig()
        self.current_index = max(0, min(start_index, len(song.slides) - 1))
        self._window: deque[str] = deque(maxlen=self.config.window_words)
        self._last_change_ts: float = -1e9
        self._slide_tokens: dict[int, list[str]] = {
            slide.index: tokenize(slide.text) for slide in song.slides
        }

    def set_current_index(self, index: int, timestamp: Optional[float] = None) -> None:
        """Sincroniza manualmente o índice (ex.: operador trocou o slide no Holyrics)."""
        self.current_index = max(0, min(index, len(self.song.slides) - 1))
        if timestamp is not None:
            self._last_change_ts = timestamp

    def reset_window(self) -> None:
        """Limpa o histórico recente de transcrição (útil após retomada de pausa)."""
        self._window.clear()

    def _in_cooldown(self, timestamp: float) -> bool:
        return (timestamp - self._last_change_ts) < self.config.cooldown_seconds

    def _anticipation_score(self, window_words: list[str]) -> float:
        current_tokens = self._slide_tokens[self.current_index]
        if not current_tokens or len(window_words) < 2:
            return 0.0

        tail_len = min(self.config.tail_words, len(current_tokens), len(window_words))
        slide_tail = " ".join(current_tokens[-tail_len:])
        spoken_tail = " ".join(window_words[-tail_len:])
        return similarity_ratio(spoken_tail, slide_tail)

    def _score_slides(self, window_text: str) -> dict[int, float]:
        scores: dict[int, float] = {}
        for slide in self.song.slides:
            base = partial_similarity(window_text, slide.text)
            if slide.index == self.current_index:
                adjusted = base + self.config.current_slide_bias
            elif slide.index == self.current_index + 1:
                adjusted = base + self.config.next_slide_bias
            elif slide.is_chorus_like:
                adjusted = base + self.config.section_jump_bias
            else:
                adjusted = base
            scores[slide.index] = round(min(adjusted, 1.0), 4)
        return scores

    def update(self, chunk: TranscriptChunk) -> AlignmentDecision:
        """Processa um novo trecho de transcrição e retorna a decisão de slide."""
        new_words = tokenize(chunk.text)
        if not new_words:
            return AlignmentDecision(
                action="HOLD",
                current_index=self.current_index,
                target_index=self.current_index,
                confidence=0.0,
                reason="Trecho vazio",
            )

        self._window.extend(new_words)
        window_words = list(self._window)
        window_text = " ".join(window_words)

        if self._in_cooldown(chunk.timestamp):
            return AlignmentDecision(
                action="HOLD",
                current_index=self.current_index,
                target_index=self.current_index,
                confidence=0.0,
                reason="Em cooldown após troca recente",
            )

        # 1. Antecipação pelo fim do slide atual (exige pelo menos um próximo slide)
        has_next = self.current_index + 1 < len(self.song.slides)
        if has_next:
            ant_score = self._anticipation_score(window_words)
            if ant_score >= self.config.anticipation_confidence:
                previous = self.current_index
                self.current_index = previous + 1
                self._last_change_ts = chunk.timestamp
                return AlignmentDecision(
                    action="ADVANCE",
                    current_index=previous,
                    target_index=self.current_index,
                    confidence=round(ant_score, 4),
                    reason=f"Antecipação no fim do slide {previous}",
                )

        # 2. Pontuação geral (usa as últimas palavras recentes para responder rápido a pulos)
        recent_text = " ".join(window_words[-min(8, len(window_words)) :])
        scores = self._score_slides(recent_text)
        best_index = max(scores, key=lambda idx: scores[idx])
        best_score = scores[best_index]
        current_score = scores[self.current_index]

        if best_score < self.config.min_confidence:
            return AlignmentDecision(
                action="HOLD",
                current_index=self.current_index,
                target_index=self.current_index,
                confidence=best_score,
                reason="Confiança baixa (possível espontâneo/ministração)",
                scores=scores,
            )

        if best_index == self.current_index:
            return AlignmentDecision(
                action="HOLD",
                current_index=self.current_index,
                target_index=self.current_index,
                confidence=best_score,
                reason="Permanece no slide atual",
                scores=scores,
            )

        # 3. Avanço direto para o próximo slide
        if best_index == self.current_index + 1 and best_score > current_score:
            previous = self.current_index
            self.current_index = best_index
            self._last_change_ts = chunk.timestamp
            return AlignmentDecision(
                action="ADVANCE",
                current_index=previous,
                target_index=best_index,
                confidence=best_score,
                reason="Progresso detectado no próximo slide",
                scores=scores,
            )

        # 4. Pulo não-linear (ex.: volta ao refrão ou ponte)
        if best_score >= self.config.jump_confidence and (best_score - current_score) >= 0.08:
            previous = self.current_index
            self.current_index = best_index
            self._last_change_ts = chunk.timestamp
            return AlignmentDecision(
                action="JUMP",
                current_index=previous,
                target_index=best_index,
                confidence=best_score,
                reason=f"Pulo estrutural para o slide {best_index}",
                scores=scores,
            )

        return AlignmentDecision(
            action="HOLD",
            current_index=self.current_index,
            target_index=self.current_index,
            confidence=best_score,
            reason="Diferença insuficiente para trocar de slide",
            scores=scores,
        )
