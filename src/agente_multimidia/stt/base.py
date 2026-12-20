from __future__ import annotations

from typing import AsyncIterator, Iterable, Protocol, Sequence

from agente_multimidia.models import TranscriptChunk


class StreamingSTT(Protocol):
    """Contrato para motores de transcrição em tempo real (nuvem ou local)."""

    def stream_transcripts(
        self,
        audio_chunks: Iterable[bytes],
        keyterms: Sequence[str] = (),
    ) -> AsyncIterator[TranscriptChunk]: ...
