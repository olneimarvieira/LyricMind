from __future__ import annotations

import re
import unicodedata
from difflib import SequenceMatcher
from typing import Iterable

try:
    from rapidfuzz import fuzz as _rapidfuzz
except ImportError:  # pragma: no cover - fallback padrão sem dependências externas
    _rapidfuzz = None

_NON_ALNUM_RE = re.compile(r"[^a-z0-9\s]+")
_WHITESPACE_RE = re.compile(r"\s+")


def normalize_text(text: str) -> str:
    """Remove acentos, pontuação e padroniza em minúsculas (PT-BR)."""
    decomposed = unicodedata.normalize("NFD", text.lower())
    without_accents = "".join(ch for ch in decomposed if unicodedata.category(ch) != "Mn")
    cleaned = _NON_ALNUM_RE.sub(" ", without_accents)
    return _WHITESPACE_RE.sub(" ", cleaned).strip()


def tokenize(text: str) -> list[str]:
    """Retorna lista de palavras normalizadas."""
    normalized = normalize_text(text)
    return normalized.split() if normalized else []


def similarity_ratio(a: str, b: str) -> float:
    """Similaridade normalizada entre 0.0 e 1.0 (usa RapidFuzz se disponível)."""
    na = normalize_text(a)
    nb = normalize_text(b)
    if not na or not nb:
        return 0.0
    if _rapidfuzz is not None:
        return float(_rapidfuzz.ratio(na, nb)) / 100.0
    return SequenceMatcher(None, na, nb).ratio()


def partial_similarity(query: str, target: str) -> float:
    """Mede o quanto `query` (trecho cantado) ocorre dentro de `target` (slide/letra)."""
    nq = normalize_text(query)
    nt = normalize_text(target)
    if not nq or not nt:
        return 0.0
    if _rapidfuzz is not None:
        return float(_rapidfuzz.partial_ratio(nq, nt)) / 100.0

    q_words = nq.split()
    t_words = nt.split()
    if len(q_words) >= len(t_words):
        return SequenceMatcher(None, nq, nt).ratio()

    best = 0.0
    window = len(q_words)
    for start in range(0, len(t_words) - window + 1):
        span = " ".join(t_words[start : start + window])
        score = SequenceMatcher(None, nq, span).ratio()
        if score > best:
            best = score
    return best


def unique_keyterms(texts: Iterable[str], limit: int = 80, min_length: int = 4) -> list[str]:
    """Extrai palavras relevantes e únicas para enviar como bias/keyterm ao STT."""
    seen: set[str] = set()
    terms: list[str] = []
    for text in texts:
        for word in tokenize(text):
            if len(word) < min_length or word in seen:
                continue
            seen.add(word)
            terms.append(word)
            if len(terms) >= limit:
                return terms
    return terms
