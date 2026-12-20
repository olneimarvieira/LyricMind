from __future__ import annotations

import unittest
from pathlib import Path

from agente_multimidia.discovery import SongIdentifier, format_lyrics_to_slides, parse_lyrics_file
from agente_multimidia.models import Slide, Song

EXAMPLE_LYRICS = Path(__file__).resolve().parents[1] / "data" / "examples" / "exemplo_louvor.txt"


class DiscoveryTests(unittest.TestCase):
    def test_format_respects_sections_and_max_lines(self) -> None:
        raw = "[Verso]\nLinha 1\nLinha 2\nLinha 3\nLinha 4\nLinha 5\n\n[Refrão]\nCoro 1\nCoro 2"
        slides = format_lyrics_to_slides(raw, max_lines_per_slide=4)
        self.assertEqual(len(slides), 3)
        self.assertEqual(slides[0].section, "Verso")
        self.assertEqual(slides[1].text, "Linha 5")
        self.assertEqual(slides[2].section, "Refrão")

    def test_identifier_finds_matching_song_from_snippet(self) -> None:
        example = parse_lyrics_file(EXAMPLE_LYRICS, song_id="1", title="Exemplo")
        other = Song(
            id="2",
            title="Outra",
            slides=(Slide(index=0, text="Santo e o Senhor dos exercitos"),),
        )
        identifier = SongIdentifier([other, example])
        matches = identifier.identify("tua graca me sustenta e renova")
        self.assertTrue(matches)
        self.assertEqual(matches[0].song.id, "1")
        self.assertEqual(matches[0].matched_slide_index, 1)


if __name__ == "__main__":
    unittest.main()
