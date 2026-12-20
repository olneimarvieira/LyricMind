from __future__ import annotations

import asyncio
import json
import time
import urllib.parse
from dataclasses import dataclass
from typing import AsyncIterator, Iterable, Sequence

from agente_multimidia.models import TranscriptChunk


@dataclass(frozen=True)
class DeepgramConfig:
    api_key: str
    model: str = "nova-3"
    language: str = "pt-BR"
    sample_rate: int = 16000
    interim_results: bool = True
    endpointing_ms: int = 200


class DeepgramStreamingClient:
    """Cliente WebSocket para Deepgram Nova-3 Multilingual (PCM linear16 mono)."""

    ENDPOINT = "wss://api.deepgram.com/v1/listen"

    def __init__(self, config: DeepgramConfig) -> None:
        self.config = config

    def build_url(self, keyterms: Sequence[str] = ()) -> str:
        params: list[tuple[str, str]] = [
            ("model", self.config.model),
            ("language", self.config.language),
            ("encoding", "linear16"),
            ("sample_rate", str(self.config.sample_rate)),
            ("channels", "1"),
            ("interim_results", str(self.config.interim_results).lower()),
            ("smart_format", "false"),
            ("punctuate", "false"),
            ("endpointing", str(self.config.endpointing_ms)),
        ]
        for term in keyterms[:80]:
            params.append(("keyterm", term))
        return f"{self.ENDPOINT}?{urllib.parse.urlencode(params)}"

    async def stream_transcripts(
        self,
        audio_chunks: Iterable[bytes],
        keyterms: Sequence[str] = (),
    ) -> AsyncIterator[TranscriptChunk]:
        if not self.config.api_key:
            raise ValueError("DEEPGRAM_API_KEY não configurada.")
        try:
            import websockets
        except ImportError as exc:  # pragma: no cover
            raise RuntimeError(
                "Dependência WebSocket ausente. Instale com: pip install -e '.[deepgram]'"
            ) from exc

        url = self.build_url(keyterms=keyterms)
        headers = {"Authorization": f"Token {self.config.api_key}"}

        async with websockets.connect(url, additional_headers=headers) as ws:
            async def sender() -> None:
                loop = asyncio.get_running_loop()
                for chunk in audio_chunks:
                    await ws.send(chunk)
                    await loop.run_in_executor(None, lambda: None)
                await ws.send(json.dumps({"type": "CloseStream"}))

            send_task = asyncio.create_task(sender())
            try:
                async for raw_message in ws:
                    payload = json.loads(raw_message)
                    if payload.get("type") != "Results":
                        continue
                    alternatives = payload.get("channel", {}).get("alternatives", [])
                    if not alternatives:
                        continue
                    best = alternatives[0]
                    transcript = str(best.get("transcript") or "").strip()
                    if not transcript:
                        continue
                    yield TranscriptChunk(
                        text=transcript,
                        timestamp=time.monotonic(),
                        is_final=bool(payload.get("is_final", False)),
                        confidence=float(best.get("confidence", 0.0)),
                    )
            finally:
                send_task.cancel()
