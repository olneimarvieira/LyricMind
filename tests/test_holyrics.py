from __future__ import annotations

import unittest
from typing import Any

from agente_multimidia.models import Slide, Song, TranscriptChunk
from agente_multimidia.projection import HolyricsClient
from agente_multimidia.runner import LiveProjectionRunner


class HolyricsAndRunnerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.calls: list[tuple[str, dict[str, Any]]] = []

    def _fake_transport(self, url: str, payload: dict[str, Any], _timeout: float) -> dict[str, Any]:
        self.calls.append((url, payload))
        if "GetSong" in url:
            return {
                "data": {
                    "id": "42",
                    "title": "Hino Teste",
                    "lyrics": "[Verso]\nLinha A\nAbrimos o coracao\n\n[Refrao]\nBrilha Tua luz aqui",
                }
            }
        return {"ok": True}

    def test_shadow_mode_blocks_mutating_calls(self) -> None:
        client = HolyricsClient(
            base_url="http://127.0.0.1:8080",
            token="tok",
            shadow_mode=True,
            transport=self._fake_transport,
        )
        result = client.next_slide()
        self.assertTrue(result["shadow"])
        self.assertEqual(len(self.calls), 0)

        # Leitura continua permitida em shadow_mode
        song = client.get_song("42")
        self.assertIsNotNone(song)
        assert song is not None
        self.assertEqual(len(song.slides), 2)
        self.assertEqual(len(self.calls), 1)

    def test_runner_pause_blocks_advance(self) -> None:
        client = HolyricsClient(
            base_url="http://127.0.0.1:8080",
            token="tok",
            shadow_mode=False,
            transport=self._fake_transport,
        )
        song = Song(
            id="1",
            title="Teste",
            slides=(
                Slide(index=0, text="Com fe e gratidao\nAbrimos o coracao"),
                Slide(index=1, text="Brilha Tua luz aqui"),
            ),
        )
        runner = LiveProjectionRunner(controller=client)
        runner.load_song(song)
        runner.pause()
        decision = runner.on_transcript(TranscriptChunk(text="abrimos o coracao", timestamp=2.0))
        self.assertIsNone(decision)
        self.assertEqual(len(self.calls), 0)

        runner.resume(current_index=0)
        decision = runner.on_transcript(TranscriptChunk(text="abrimos o coracao", timestamp=5.0))
        self.assertIsNotNone(decision)
        assert decision is not None
        self.assertEqual(decision.action, "ADVANCE")
        self.assertIn("ActionNext", self.calls[0][0])


if __name__ == "__main__":
    unittest.main()
