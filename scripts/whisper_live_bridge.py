#!/usr/bin/env python3
"""Bridge NDJSON em tempo real para o app .NET usando mlx-whisper local (Apple Silicon).

Modos:
  - file: reproduz um trecho WAV via `afplay` (macOS) em sincronia e transcreve janelas deslizantes.
  - mic:  captura áudio ao vivo via `sounddevice` (microfone do Mac ou BlackHole 2ch).

Saída em stdout (1 objeto JSON por linha):
  {"type":"status","message":"..."}
  {"type":"ready","warmup_ms":1234}
  {"type":"chunk","text":"palavras novas","full_text":"janela inteira","timestamp":4.2,"latency_ms":263}
  {"type":"error","message":"..."}
  {"type":"done"}
"""

from __future__ import annotations

import argparse
import json
import os
import re
import signal
import subprocess
import sys
import tempfile
import threading
import time
import unicodedata
import wave
from pathlib import Path

if not os.getenv("SSL_CERT_FILE") and Path("/etc/ssl/cert.pem").exists():
    os.environ["SSL_CERT_FILE"] = "/etc/ssl/cert.pem"

import numpy as np  # noqa: E402
import mlx_whisper  # noqa: E402

SAMPLE_RATE = 16000
DEFAULT_MODEL = "mlx-community/whisper-large-v3-turbo-q4"

_HALLUCINATIONS = (
    "obrigado por assistir",
    "legendas pela comunidade",
    "inscreva-se no canal",
    "amara.org",
    "tchau",
    "música",
)
_NON_ALNUM = re.compile(r"[^a-z0-9\s]+")


def emit(payload: dict) -> None:
    sys.stdout.write(json.dumps(payload, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def _norm_tokens(text: str) -> list[str]:
    decomposed = unicodedata.normalize("NFD", text.lower())
    clean = "".join(ch for ch in decomposed if unicodedata.category(ch) != "Mn")
    clean = _NON_ALNUM.sub(" ", clean)
    return [w for w in clean.split() if w]


def extract_delta(prev_text: str, curr_text: str) -> str:
    """Retorna apenas as palavras novas comparando sufixo da janela anterior com prefixo da atual."""
    prev_toks = _norm_tokens(prev_text)
    curr_raw = [w for w in curr_text.strip().split() if w]
    curr_toks = _norm_tokens(curr_text)
    if not curr_toks:
        return ""
    if not prev_toks:
        return curr_text.strip()

    max_overlap = min(len(prev_toks), len(curr_toks))
    overlap = 0
    for k in range(max_overlap, 0, -1):
        if prev_toks[-k:] == curr_toks[:k]:
            overlap = k
            break

    if overlap == len(curr_toks):
        return ""
    if overlap > 0 and overlap < len(curr_raw):
        return " ".join(curr_raw[overlap:]).strip()
    if overlap > 0:
        return ""

    # Sem sobreposição exata (ex.: mudança de frase ou leve correção): emite só as últimas 4 palavras
    return " ".join(curr_raw[-min(4, len(curr_raw)) :]).strip()


def is_hallucination(text: str) -> bool:
    norm = " ".join(_norm_tokens(text))
    if len(norm) < 2:
        return True
    return any(h in norm for h in _HALLUCINATIONS)


def transcribe_window(audio: np.ndarray, model_repo: str, prompt: str | None) -> tuple[str, float]:
    t0 = time.monotonic()
    res = mlx_whisper.transcribe(
        audio,
        path_or_hf_repo=model_repo,
        language="pt",
        initial_prompt=prompt or None,
        condition_on_previous_text=False,
    )
    dt_ms = (time.monotonic() - t0) * 1000.0
    segments = res.get("segments") or []
    kept: list[str] = []
    for seg in segments:
        if float(seg.get("no_speech_prob", 0.0)) > 0.78:
            continue
        txt = str(seg.get("text") or "").strip()
        if txt and not is_hallucination(txt):
            kept.append(txt)
    if not kept:
        raw = str(res.get("text") or "").strip()
        if raw and not is_hallucination(raw) and not segments:
            kept.append(raw)
    return " ".join(kept).strip(), dt_ms


def watch_stdin(stop_event: threading.Event) -> None:
    try:
        for line in sys.stdin:
            if line.strip().lower() == "stop":
                break
    except Exception:
        pass
    stop_event.set()


def run_file_mode(args: argparse.Namespace, prompt: str | None, stop_event: threading.Event) -> None:
    audio_path = Path(args.audio)
    if not audio_path.exists():
        emit({"type": "error", "message": f"Arquivo não encontrado: {audio_path}"})
        return

    with wave.open(str(audio_path), "rb") as src:
        sr = src.getframerate()
        if sr != SAMPLE_RATE:
            emit({"type": "error", "message": f"WAV precisa ser {SAMPLE_RATE} Hz (recebido {sr} Hz)."})
            return
        total_frames = src.getnframes()
        start_frame = min(int(args.start_seconds * sr), total_frames)
        if args.duration_seconds > 0:
            read_frames = min(int(args.duration_seconds * sr), total_frames - start_frame)
        else:
            read_frames = total_frames - start_frame
        src.setpos(start_frame)
        raw_bytes = src.readframes(read_frames)
        params = src.getparams()

    samples = np.frombuffer(raw_bytes, dtype=np.int16).astype(np.float32) / 32768.0
    clip_duration = len(samples) / float(SAMPLE_RATE)

    with tempfile.NamedTemporaryFile(suffix=".wav", delete=False) as tmp:
        tmp_path = Path(tmp.name)
    try:
        with wave.open(str(tmp_path), "wb") as dst:
            dst.setparams(params)
            dst.writeframes(raw_bytes)

        emit({"type": "status", "message": f"Tocando {audio_path.name} ({clip_duration:.0f}s) e transcrevendo ao vivo..."})
        player = subprocess.Popen(
            ["/usr/bin/afplay", str(tmp_path)],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        t0 = time.monotonic()
        next_tick = 1.6  # aguarda 1.6s iniciais antes da 1ª janela
        prev_text = ""

        try:
            while not stop_event.is_set():
                elapsed = time.monotonic() - t0
                if elapsed >= clip_duration + 0.5 or player.poll() is not None:
                    break
                if elapsed < next_tick:
                    time.sleep(min(0.05, next_tick - elapsed))
                    continue

                end_idx = min(len(samples), int(elapsed * SAMPLE_RATE))
                win_len = int(args.window * SAMPLE_RATE)
                start_idx = max(0, end_idx - win_len)
                window_audio = samples[start_idx:end_idx]

                if len(window_audio) >= SAMPLE_RATE and float(np.sqrt(np.mean(window_audio ** 2))) > 0.004:
                    full_text, lat_ms = transcribe_window(window_audio, args.model, prompt)
                    if full_text:
                        delta = extract_delta(prev_text, full_text)
                        prev_text = full_text
                        if delta:
                            emit({
                                "type": "chunk",
                                "text": delta,
                                "full_text": full_text,
                                "timestamp": round(elapsed, 2),
                                "latency_ms": round(lat_ms, 0),
                            })
                        else:
                            emit({"type": "silence", "timestamp": round(elapsed, 2)})
                    else:
                        emit({"type": "silence", "timestamp": round(elapsed, 2)})
                else:
                    emit({"type": "silence", "timestamp": round(elapsed, 2)})
                next_tick = max(next_tick + args.step, time.monotonic() - t0 + 0.15)
        finally:
            if player.poll() is None:
                player.terminate()
                try:
                    player.wait(timeout=1.5)
                except subprocess.TimeoutExpired:
                    player.kill()
    finally:
        tmp_path.unlink(missing_ok=True)


def run_mic_mode(args: argparse.Namespace, prompt: str | None, stop_event: threading.Event) -> None:
    try:
        import sounddevice as sd
    except ImportError:
        emit({"type": "error", "message": "sounddevice não instalado na .venv."})
        return

    device = None
    if args.device and args.device.lower() != "default":
        device = int(args.device) if args.device.isdigit() else args.device

    win_len = int(args.window * SAMPLE_RATE)
    ring = np.zeros(win_len, dtype=np.float32)
    filled = 0
    lock = threading.Lock()

    def callback(indata, frames, time_info, status) -> None:  # type: ignore[no-untyped-def]
        nonlocal ring, filled
        mono = indata[:, 0]
        n = len(mono)
        with lock:
            if n >= win_len:
                ring[:] = mono[-win_len:]
                filled = win_len
            else:
                ring = np.roll(ring, -n)
                ring[-n:] = mono
                filled = min(win_len, filled + n)

    try:
        stream = sd.InputStream(
            samplerate=SAMPLE_RATE,
            channels=1,
            dtype="float32",
            device=device,
            blocksize=1600,
            callback=callback,
        )
    except Exception as exc:
        emit({"type": "error", "message": f"Erro ao abrir microfone: {exc}"})
        return

    dev_label = args.device or "padrão do Mac"
    emit({"type": "status", "message": f"Escutando microfone ({dev_label})..."})
    t0 = time.monotonic()
    prev_text = ""

    with stream:
        while not stop_event.is_set():
            time.sleep(args.step)
            if stop_event.is_set():
                break
            with lock:
                if filled < SAMPLE_RATE:
                    continue
                window_audio = ring[-filled:].copy()
            rms = float(np.sqrt(np.mean(window_audio ** 2)))
            now_s = round(time.monotonic() - t0, 2)
            if rms < 0.004:
                emit({"type": "silence", "timestamp": now_s})
                continue
            full_text, lat_ms = transcribe_window(window_audio, args.model, prompt)
            if full_text:
                delta = extract_delta(prev_text, full_text)
                prev_text = full_text
                if delta:
                    emit({
                        "type": "chunk",
                        "text": delta,
                        "full_text": full_text,
                        "timestamp": now_s,
                        "latency_ms": round(lat_ms, 0),
                    })
                else:
                    emit({"type": "silence", "timestamp": now_s})
            else:
                emit({"type": "silence", "timestamp": now_s})


def main() -> int:
    parser = argparse.ArgumentParser(description="Bridge ao vivo mlx-whisper -> NDJSON stdout.")
    parser.add_argument("--mode", choices=["file", "mic"], required=True)
    parser.add_argument("--audio", default="", help="Caminho do WAV 16 kHz mono (modo file).")
    parser.add_argument("--start-seconds", type=float, default=0.0)
    parser.add_argument("--duration-seconds", type=float, default=0.0, help="0 = até o fim.")
    parser.add_argument("--device", default="default", help="Nome ou índice do dispositivo (modo mic).")
    parser.add_argument("--window", type=float, default=4.0, help="Janela deslizante em segundos.")
    parser.add_argument("--step", type=float, default=1.2, help="Intervalo entre transcrições em segundos.")
    parser.add_argument("--prompt-file", default="", help="Arquivo UTF-8 com a letra/prompt.")
    parser.add_argument("--model", default=DEFAULT_MODEL)
    args = parser.parse_args()

    prompt: str | None = None
    if args.prompt_file and Path(args.prompt_file).exists():
        raw_p = Path(args.prompt_file).read_text(encoding="utf-8")
        # Remove marcadores [Refrão] e mantém as primeiras ~120 palavras como prompt
        clean_p = re.sub(r"\[[^\]]+\]", " ", raw_p)
        prompt = " ".join(clean_p.split()[:120]).strip() or None

    stop_event = threading.Event()
    signal.signal(signal.SIGTERM, lambda *_: stop_event.set())
    signal.signal(signal.SIGINT, lambda *_: stop_event.set())
    threading.Thread(target=watch_stdin, args=(stop_event,), daemon=True).start()

    emit({"type": "status", "message": "Carregando Whisper local na GPU (Metal)..."})
    t_warm = time.monotonic()
    try:
        mlx_whisper.transcribe(
            np.zeros(SAMPLE_RATE, dtype=np.float32),
            path_or_hf_repo=args.model,
            language="pt",
        )
    except Exception as exc:
        emit({"type": "error", "message": f"Falha ao carregar Whisper: {exc}"})
        return 1
    emit({"type": "ready", "warmup_ms": round((time.monotonic() - t_warm) * 1000.0, 0)})

    if args.mode == "file":
        run_file_mode(args, prompt, stop_event)
    else:
        run_mic_mode(args, prompt, stop_event)

    emit({"type": "done"})
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
