from __future__ import annotations

import unittest
from pathlib import Path

from agente_multimidia.aligner import SlideTracker
from agente_multimidia.config import AlignerConfig
from agente_multimidia.discovery import parse_lyrics_file
from agente_multimidia.models import TranscriptChunk

EXAMPLE_LYRICS = Path(__file__).resolve().parents[1] / "data" / "examples" / "exemplo_louvor.txt"


class SlideTrackerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.song = parse_lyrics_file(EXAMPLE_LYRICS)
        self.tracker = SlideTracker(self.song, config=AlignerConfig(cooldown_seconds=1.0))

    def test_holds_on_opening_line_of_current_slide(self) -> None:
        decision = self.tracker.update(
            TranscriptChunk(text="na calma desta manha ergamos nossa cancao", timestamp=0.0)
        )
        self.assertEqual(decision.action, "HOLD")
        self.assertEqual(decision.target_index, 0)

    def test_advances_with_anticipation_at_end_of_slide(self) -> None:
        self.tracker.update(TranscriptChunk(text="com fe e gratidao", timestamp=0.0))
        decision = self.tracker.update(TranscriptChunk(text="abrimos o coracao", timestamp=2.0))
        self.assertEqual(decision.action, "ADVANCE")
        self.assertEqual(decision.target_index, 1)

    def test_respects_cooldown_after_change(self) -> None:
        first = self.tracker.update(TranscriptChunk(text="abrimos o coracao", timestamp=2.0))
        self.assertEqual(first.action, "ADVANCE")
        second = self.tracker.update(TranscriptChunk(text="renova o meu viver", timestamp=2.4))
        self.assertEqual(second.action, "HOLD")
        self.assertEqual(second.target_index, 1)

    def test_holds_on_spontaneous_speech_or_preaching(self) -> None:
        self.tracker.set_current_index(2, timestamp=0.0)
        decision = self.tracker.update(
            TranscriptChunk(text="igreja levanta as maos vamos orar agora irmaos", timestamp=3.0)
        )
        self.assertEqual(decision.action, "HOLD")
        self.assertEqual(decision.target_index, 2)

    def test_jumps_back_to_chorus(self) -> None:
        self.tracker.set_current_index(2, timestamp=0.0)
        decision = self.tracker.update(
            TranscriptChunk(text="brilha tua luz aqui guia os passos ate o fim", timestamp=3.0)
        )
        self.assertEqual(decision.action, "JUMP")
        self.assertEqual(decision.target_index, 1)


if __name__ == "__main__":
    unittest.main()
