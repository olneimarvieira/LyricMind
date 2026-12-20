from __future__ import annotations

import os
from dataclasses import dataclass
from typing import Literal

AudioProfile = Literal["full_mix", "vocal_aux"]


def _env_bool(name: str, default: bool) -> bool:
    raw = os.getenv(name)
    if raw is None:
        return default
    return raw.strip().lower() in {"1", "true", "yes", "sim", "on"}


@dataclass(frozen=True)
class AlignerConfig:
    """Parâmetros do algoritmo de alinhamento de slides (P0)."""

    window_words: int = 18
    tail_words: int = 3
    min_confidence: float = 0.62
    anticipation_confidence: float = 0.68
    jump_confidence: float = 0.78
    cooldown_seconds: float = 1.5
    current_slide_bias: float = 0.08
    next_slide_bias: float = 0.12
    section_jump_bias: float = 0.05


@dataclass(frozen=True)
class Settings:
    """Configurações globais carregadas de variáveis de ambiente."""

    holyrics_base_url: str = "http://127.0.0.1:8080"
    holyrics_token: str = ""
    shadow_mode: bool = True
    audio_profile: AudioProfile = "full_mix"
    sample_rate: int = 16000
    deepgram_api_key: str = ""
    deepgram_model: str = "nova-3"
    deepgram_language: str = "pt-BR"
    aligner: AlignerConfig = AlignerConfig()

    @classmethod
    def from_env(cls) -> "Settings":
        profile = os.getenv("AUDIO_PROFILE", "full_mix").strip().lower()
        audio_profile: AudioProfile = "vocal_aux" if profile == "vocal_aux" else "full_mix"

        return cls(
            holyrics_base_url=os.getenv("HOLYRICS_BASE_URL", "http://127.0.0.1:8080").rstrip("/"),
            holyrics_token=os.getenv("HOLYRICS_TOKEN", ""),
            shadow_mode=_env_bool("SHADOW_MODE", True),
            audio_profile=audio_profile,
            sample_rate=int(os.getenv("AUDIO_SAMPLE_RATE", "16000")),
            deepgram_api_key=os.getenv("DEEPGRAM_API_KEY", ""),
            deepgram_model=os.getenv("DEEPGRAM_MODEL", "nova-3"),
            deepgram_language=os.getenv("DEEPGRAM_LANGUAGE", "pt-BR"),
            aligner=AlignerConfig(
                min_confidence=float(os.getenv("ALIGNER_MIN_CONFIDENCE", "0.62")),
                anticipation_confidence=float(os.getenv("ALIGNER_ANTICIPATION_CONFIDENCE", "0.68")),
                jump_confidence=float(os.getenv("ALIGNER_JUMP_CONFIDENCE", "0.78")),
                cooldown_seconds=float(os.getenv("ALIGNER_COOLDOWN_SECONDS", "1.5")),
            ),
        )
