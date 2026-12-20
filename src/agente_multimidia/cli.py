from __future__ import annotations

import argparse
import sys

from agente_multimidia.aligner import SlideTracker
from agente_multimidia.config import Settings
from agente_multimidia.discovery import SongIdentifier, format_lyrics_to_slides, parse_lyrics_file
from agente_multimidia.models import TranscriptChunk
from agente_multimidia.projection import HolyricsClient, HolyricsError


def _cmd_simulate(args: argparse.Namespace) -> int:
    song = parse_lyrics_file(args.lyrics)
    tracker = SlideTracker(song=song)
    print(f"Música carregada: {song.title} ({len(song.slides)} slides)")
    print("Slide inicial [0]:")
    print(song.slides[0].text)
    print("-" * 50)

    if args.interactive:
        print("Digite trechos cantados (ou 'sair'):")
        ts = 0.0
        for raw in sys.stdin:
            line = raw.strip()
            if line.lower() in {"sair", "exit", "quit"}:
                break
            ts += 2.0
            decision = tracker.update(TranscriptChunk(text=line, timestamp=ts))
            print(
                f"  t={ts:4.1f}s | {decision.action:7s} | "
                f"{decision.current_index} -> {decision.target_index} "
                f"(conf={decision.confidence:.2f}) | {decision.reason}"
            )
        return 0

    demo_stream = [
        (0.0, "na calma desta manha ergamos nossa cancao"),
        (3.0, "com fe e gratidao abrimos o coracao"),
        (6.0, "brilha tua luz aqui guia os passos"),
        (9.0, "tua graca me sustenta e renova o meu viver"),
        (12.0, "mesmo em meio a tempestade tua voz traz calmaria"),
        (15.0, "igreja levanta as maos vamos adorar agora"),
        (18.0, "brilha tua luz aqui guia os passos ate o fim"),
    ]
    for ts, text in demo_stream:
        decision = tracker.update(TranscriptChunk(text=text, timestamp=ts))
        print(f"t={ts:4.1f}s | \"{text}\"")
        print(
            f"   -> {decision.action:7s} | slide {decision.current_index} -> {decision.target_index} "
            f"(conf={decision.confidence:.2f}) | {decision.reason}"
        )
    return 0


def _cmd_format(args: argparse.Namespace) -> int:
    song = parse_lyrics_file(args.lyrics)
    slides = format_lyrics_to_slides(song.full_text, max_lines_per_slide=args.max_lines)
    for slide in slides:
        header = f" [{slide.section}]" if slide.section else ""
        print(f"=== Slide {slide.index}{header} ===")
        print(slide.text)
    return 0


def _cmd_identify(args: argparse.Namespace) -> int:
    catalog = [parse_lyrics_file(path, song_id=str(i)) for i, path in enumerate(args.lyrics)]
    identifier = SongIdentifier(catalog)
    matches = identifier.identify(args.query)
    if not matches:
        print("Nenhum louvor encontrado com confiança suficiente.")
        return 0
    for item in matches:
        print(f"- {item.song.title} | score={item.score:.2f} | slide={item.matched_slide_index}")
    return 0


def _cmd_check_holyrics(_args: argparse.Namespace) -> int:
    settings = Settings.from_env()
    client = HolyricsClient(
        base_url=settings.holyrics_base_url,
        token=settings.holyrics_token,
        shadow_mode=True,
    )
    try:
        info = client.get_current_presentation()
    except HolyricsError as exc:
        print(f"Erro ao conectar no Holyrics: {exc}", file=sys.stderr)
        return 1
    print("Conexão OK com Holyrics! Apresentação atual:")
    print(info)
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="agente-multimidia",
        description="Passagem automática de slides ao vivo (P0) e descoberta de letras (P1).",
    )
    sub = parser.add_subparsers(dest="command", required=True)

    p_sim = sub.add_parser("simulate", help="Simula o alinhador de slides offline.")
    p_sim.add_argument("--lyrics", required=True, help="Caminho para arquivo .txt de letra.")
    p_sim.add_argument("--interactive", action="store_true", help="Lê trechos digitados no terminal.")
    p_sim.set_defaults(func=_cmd_simulate)

    p_fmt = sub.add_parser("format", help="Quebra uma letra bruta em slides.")
    p_fmt.add_argument("--lyrics", required=True, help="Caminho para arquivo .txt de letra.")
    p_fmt.add_argument("--max-lines", type=int, default=4, help="Máximo de linhas por slide.")
    p_fmt.set_defaults(func=_cmd_format)

    p_id = sub.add_parser("identify", help="Identifica um louvor no catálogo local.")
    p_id.add_argument("--lyrics", nargs="+", required=True, help="Arquivos .txt do catálogo.")
    p_id.add_argument("--query", required=True, help="Trecho cantado/transcrito.")
    p_id.set_defaults(func=_cmd_identify)

    p_chk = sub.add_parser("check-holyrics", help="Testa conexão somente leitura com o Holyrics.")
    p_chk.set_defaults(func=_cmd_check_holyrics)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    return int(args.func(args))


if __name__ == "__main__":
    raise SystemExit(main())
