from __future__ import annotations

import queue
from typing import Iterator, Optional, Protocol

from agente_multimidia.config import AudioProfile


class AudioSource(Protocol):
    """Fonte de blocos PCM 16-bit mono (little-endian)."""

    sample_rate: int
    profile: AudioProfile

    def stream(self) -> Iterator[bytes]: ...

    def close(self) -> None: ...


class MicrophoneSource:
    """Captura áudio ao vivo via `sounddevice` (microfone ou saída da mesa/PA).

    Nota sobre perfis:
    - `full_mix`: áudio completo com banda (ex.: mix do PA/YouTube). Evita gate
      agressivo por amplitude simples, deixando o STT + keyterms filtrar o vocal.
    - `vocal_aux`: saída auxiliar isolada com a voz do dirigente (melhor precisão).
    """

    def __init__(
        self,
        sample_rate: int = 16000,
        chunk_ms: int = 100,
        device: Optional[int | str] = None,
        profile: AudioProfile = "full_mix",
    ) -> None:
        self.sample_rate = sample_rate
        self.chunk_frames = int(sample_rate * chunk_ms / 1000)
        self.device = device
        self.profile = profile
        self._queue: queue.Queue[Optional[bytes]] = queue.Queue()
        self._stream = None

    def stream(self) -> Iterator[bytes]:
        try:
            import sounddevice as sd
        except ImportError as exc:  # pragma: no cover
            raise RuntimeError(
                "Dependência de áudio ausente. Instale com: pip install -e '.[audio]'"
            ) from exc

        def callback(indata, frames, time_info, status) -> None:  # type: ignore[no-untyped-def]
            if status:
                return
            self._queue.put(bytes(indata))

        self._stream = sd.RawInputStream(
            samplerate=self.sample_rate,
            blocksize=self.chunk_frames,
            device=self.device,
            dtype="int16",
            channels=1,
            callback=callback,
        )
        self._stream.start()
        try:
            while True:
                chunk = self._queue.get()
                if chunk is None:
                    break
                yield chunk
        finally:
            self.close()

    def close(self) -> None:
        if self._stream is not None:
            self._stream.stop()
            self._stream.close()
            self._stream = None
        self._queue.put(None)
