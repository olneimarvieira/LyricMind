from __future__ import annotations

import json
import logging
import urllib.error
import urllib.parse
import urllib.request
from typing import Any, Callable, Optional

from agente_multimidia.discovery.formatter import format_lyrics_to_slides
from agente_multimidia.models import Slide, Song

logger = logging.getLogger(__name__)

HttpTransport = Callable[[str, dict[str, Any], float], dict[str, Any]]


class HolyricsError(RuntimeError):
    """Erro de comunicação com o Holyrics API Server."""


def _default_transport(url: str, payload: dict[str, Any], timeout: float) -> dict[str, Any]:
    body = json.dumps(payload).encode("utf-8")
    request = urllib.request.Request(
        url,
        data=body,
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read().decode("utf-8").strip()
            return json.loads(raw) if raw else {}
    except (urllib.error.URLError, TimeoutError, json.JSONDecodeError) as exc:
        raise HolyricsError(f"Falha ao chamar Holyrics em {url}: {exc}") from exc


class HolyricsClient:
    """Cliente HTTP para o Holyrics API Server local.

    Referência: https://github.com/holyrics/API-Server
    Habilite em: Arquivo > Configurações > API Server.
    """

    def __init__(
        self,
        base_url: str,
        token: str,
        shadow_mode: bool = True,
        timeout: float = 2.0,
        transport: Optional[HttpTransport] = None,
    ) -> None:
        self.base_url = base_url.rstrip("/")
        self.token = token
        self.shadow_mode = shadow_mode
        self.timeout = timeout
        self._transport = transport or _default_transport

    def _call(self, action: str, payload: Optional[dict[str, Any]] = None, mutating: bool = False) -> dict[str, Any]:
        body = payload or {}
        if mutating and self.shadow_mode:
            logger.info("[SHADOW] %s payload=%s", action, body)
            return {"shadow": True, "action": action, "payload": body}

        query = urllib.parse.urlencode({"token": self.token})
        url = f"{self.base_url}/api/{action}?{query}"
        return self._transport(url, body, self.timeout)

    def next_slide(self) -> dict[str, Any]:
        return self._call("ActionNext", {}, mutating=True)

    def previous_slide(self) -> dict[str, Any]:
        return self._call("ActionPrevious", {}, mutating=True)

    def go_to_index(self, index: int) -> dict[str, Any]:
        # Nota: valide o nome exato do campo (`index`) conforme a versão instalada do Holyrics.
        return self._call("ActionGoToIndex", {"index": index}, mutating=True)

    def go_to_section(self, description: str) -> dict[str, Any]:
        return self._call("ActionGoToSlideDescription", {"description": description}, mutating=True)

    def show_song(self, song_id: str, initial_index: int = 0) -> dict[str, Any]:
        return self._call("ShowSong", {"id": song_id, "initial_index": initial_index}, mutating=True)

    def get_current_presentation(self) -> dict[str, Any]:
        return self._call("GetCurrentPresentation", {}, mutating=False)

    def get_slide_descriptions(self) -> dict[str, Any]:
        return self._call("GetSlideDescriptions", {}, mutating=False)

    def get_song(self, song_id: str) -> Optional[Song]:
        response = self._call("GetSong", {"id": song_id}, mutating=False)
        data = response.get("data", response)
        if not isinstance(data, dict) or not data:
            return None

        title = str(data.get("title") or song_id)
        artist = str(data.get("artist") or "")
        slides = self._extract_slides(data)
        return Song(id=str(data.get("id") or song_id), title=title, artist=artist, slides=slides)

    def create_song(self, song: Song) -> dict[str, Any]:
        """Cria uma nova música no Holyrics (P1).

        Requer Holyrics Plan e permissão avançada de script nas configurações.
        """
        payload = {
            "type": "CreateSong",
            "data": {
                "title": song.title,
                "artist": song.artist,
                "lyrics": "\n\n".join(slide.text for slide in song.slides),
            },
        }
        return self._call("CreateItem", payload, mutating=True)

    @staticmethod
    def _extract_slides(data: dict[str, Any]) -> tuple[Slide, ...]:
        raw_paragraphs = data.get("paragraphs")
        if isinstance(raw_paragraphs, list) and raw_paragraphs:
            slides: list[Slide] = []
            for idx, item in enumerate(raw_paragraphs):
                if isinstance(item, dict):
                    text = str(item.get("text") or "").strip()
                    section = item.get("description")
                else:
                    text = str(item).strip()
                    section = None
                if text:
                    slides.append(Slide(index=idx, text=text, section=section))
            if slides:
                return tuple(slides)

        raw_lyrics = str(data.get("lyrics") or "")
        return format_lyrics_to_slides(raw_lyrics) if raw_lyrics else ()
