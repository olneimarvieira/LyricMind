from __future__ import annotations

import logging
from typing import Optional

from agente_multimidia.aligner import SlideTracker
from agente_multimidia.config import AlignerConfig
from agente_multimidia.models import AlignmentDecision, Song, TranscriptChunk
from agente_multimidia.projection import ProjectionController
from agente_multimidia.text_utils import unique_keyterms

logger = logging.getLogger(__name__)


class LiveProjectionRunner:
    """Orquestra o fluxo P0 (STT -> Alinhador -> Holyrics) com pausa imediata."""

    def __init__(
        self,
        controller: ProjectionController,
        aligner_config: Optional[AlignerConfig] = None,
    ) -> None:
        self.controller = controller
        self.aligner_config = aligner_config or AlignerConfig()
        self.tracker: Optional[SlideTracker] = None
        self.paused: bool = False

    def load_song(self, song: Song, start_index: int = 0) -> list[str]:
        """Carrega a música ativa e retorna keyterms para enviar ao STT."""
        self.tracker = SlideTracker(song=song, config=self.aligner_config, start_index=start_index)
        return unique_keyterms(slide.text for slide in song.slides)

    def pause(self) -> None:
        """Kill-switch: interrompe imediatamente o envio de comandos."""
        self.paused = True
        logger.info("Automação pausada pelo operador.")

    def resume(self, current_index: Optional[int] = None) -> None:
        """Retoma a automação limpando o histórico antigo de transcrição."""
        self.paused = False
        if self.tracker is not None:
            self.tracker.reset_window()
            if current_index is not None:
                self.tracker.set_current_index(current_index)
        logger.info("Automação retomada.")

    def on_transcript(self, chunk: TranscriptChunk) -> Optional[AlignmentDecision]:
        """Processa um trecho transcrito e dispara a troca de slide quando necessário."""
        if self.paused or self.tracker is None:
            return None

        decision = self.tracker.update(chunk)
        if decision.action == "ADVANCE":
            if decision.target_index == decision.current_index + 1:
                self.controller.next_slide()
            else:
                self.controller.go_to_index(decision.target_index)
        elif decision.action == "JUMP":
            self.controller.go_to_index(decision.target_index)

        return decision
