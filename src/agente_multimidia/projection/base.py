from __future__ import annotations

from typing import Any, Optional, Protocol

from agente_multimidia.models import Song


class ProjectionController(Protocol):
    """Contrato para softwares de projeção (Holyrics hoje; Spresenter no futuro)."""

    shadow_mode: bool

    def next_slide(self) -> dict[str, Any]: ...

    def previous_slide(self) -> dict[str, Any]: ...

    def go_to_index(self, index: int) -> dict[str, Any]: ...

    def go_to_section(self, description: str) -> dict[str, Any]: ...

    def get_current_presentation(self) -> dict[str, Any]: ...

    def get_song(self, song_id: str) -> Optional[Song]: ...

    def create_song(self, song: Song) -> dict[str, Any]: ...
