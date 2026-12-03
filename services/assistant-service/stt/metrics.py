"""Scores Vietnamese STT: text normalisation, WER, CER, key-phrase hit rate.

Symmetric normalisation (applied equally to the reference and the STT output) so harmless differences aren't penalised:
- case, punctuation, old/new tone-mark placement ("hoà" = "hòa", "huỷ" = "hủy");
- numbers in words or digits ("tám giờ" = "8 giờ", "năm mốt ca" ~ "51K", "ba mươi nghìn" = "30.000");
- common STT abbreviations ("8h" = "8 giờ", "30k" = "30 nghìn").
Every number is split into single digits, so reading a plate digit by digit ("một hai ba") or in groups ("một trăm hai mươi ba")
both compare equal to "123".
"""
from __future__ import annotations

import re
import unicodedata

DIGIT_WORDS = {
    "không": 0, "một": 1, "mốt": 1, "hai": 2, "ba": 3, "bốn": 4, "tư": 4, "năm": 5, "lăm": 5,
    "sáu": 6, "bảy": 7, "bẩy": 7, "tám": 8, "chín": 9,
}
COLLOQUIAL_UNITS = {"mốt", "lăm", "tư"}          # "năm mốt" = 51, "hai lăm" = 25, "ba tư" = 34
BIG_MULTIPLIERS = {"nghìn": 1_000, "ngàn": 1_000, "triệu": 1_000_000, "tỷ": 1_000_000_000, "tỉ": 1_000_000_000}
NUMBER_WORDS = set(DIGIT_WORDS) | set(BIG_MULTIPLIERS) | {"mười", "mươi", "trăm", "linh", "lẻ"}

# Old tone-mark placement (mark on the second vowel) → new style, only when the syllable has no final consonant.
_TONE_SHIFT = {
    "oà": "òa", "oá": "óa", "oả": "ỏa", "oã": "õa", "oạ": "ọa",
    "oè": "òe", "oé": "óe", "oẻ": "ỏe", "oẽ": "õe", "oẹ": "ọe",
    "uỳ": "ùy", "uý": "úy", "uỷ": "ủy", "uỹ": "ũy", "uỵ": "ụy",
}
_TONE_SHIFT_RE = re.compile("(" + "|".join(_TONE_SHIFT) + r")(?![a-zà-ỹđ])")


def normalize(text: str | None) -> str:
    """Normalised text, tokens separated by single spaces."""
    return " ".join(tokens(text))


def tokens(text: str | None) -> list[str]:
    s = unicodedata.normalize("NFC", (text or "").lower())
    s = _TONE_SHIFT_RE.sub(lambda m: _TONE_SHIFT[m.group(1)], s)
    s = re.sub(r"\b(\d{1,2}):00\b", r"\1 giờ", s)                   # 8:00
    s = re.sub(r"\b(\d{1,2}):(\d{2})\b", r"\1 giờ \2", s)            # 8:30
    # 8h30, 8h, 30k – but leave plates with an H/K series alone ("29H-123.45", "51K 12345", "51K12345").
    s = re.sub(r"(\d)\s*h(\d{2})\b(?![.\-]\d)", r"\1 giờ \2", s)
    s = re.sub(r"(\d)\s*h\b(?!\s*[.\-]?\s*\d)", r"\1 giờ", s)
    s = re.sub(r"(\d)\s*k\b(?!\s*[.\-]?\s*\d)", r"\1 nghìn", s)
    s = re.sub(r"(\d)\s*(?:đ|vnđ|vnd)\b", r"\1 đồng", s)
    s = re.sub(r"(?<=[0-9a-zà-ỹđ])[.,\-](?=[0-9a-zà-ỹđ])", "", s)    # 51K-123.45, 30.000
    s = re.sub(r"[^0-9a-zà-ỹđ]+", " ", s)
    words: list[str] = []
    for word in s.split():
        # "51k12345" → "51", "k", "12345": split letters ↔ digits so plates compare with spaced-out readings.
        words.extend(re.findall(r"\d+|[^\d]+", word))
    return _numbers_to_digits(words)


def _numbers_to_digits(words: list[str]) -> list[str]:
    out: list[str] = []
    i = 0
    while i < len(words):
        if not _is_number_token(words[i]):
            out.append(words[i])
            i += 1
            continue
        j = i
        while j < len(words) and _is_number_token(words[j]):
            j += 1
        values = _parse_run(words[i:j])
        if values:
            out.extend(digit for value in values for digit in str(value))
        else:                       # e.g. only "lẻ" – not a number
            out.extend(words[i:j])
        i = j
    return out


def _is_number_token(word: str) -> bool:
    return word.isdigit() or word in NUMBER_WORDS


class _Number:
    def __init__(self) -> None:
        self.total = 0        # the part already multiplied by thousand/million/billion
        self.group = 0        # the part below 1000 being built
        self.pending: int | None = None   # the digit just read, place value not known yet
        self.has_tens = False
        self.started = False

    def value(self) -> int:
        return self.total + self.group + (self.pending or 0)


def _parse_run(words: list[str]) -> list[int]:
    """A run of number words → numbers. Separate digit words ("một hai ba") give several one-digit numbers."""
    numbers: list[int] = []
    cur = _Number()

    def flush() -> None:
        nonlocal cur
        if cur.started:
            numbers.append(cur.value())
        cur = _Number()

    for i, word in enumerate(words):
        if word.isdigit() or word in DIGIT_WORDS:
            digit = int(word) if word.isdigit() else DIGIT_WORDS[word]
            nxt = words[i + 1] if i + 1 < len(words) else None
            if (i > 0 and words[i - 1] in BIG_MULTIPLIERS
                    and nxt not in ("trăm", "mươi", "mười", *BIG_MULTIPLIERS)):
                # "mười lăm nghìn | một giờ": a number after "nghìn" without a place word starts a new number.
                flush()
                cur.pending = digit
                cur.started = True
                continue
            if cur.pending is None:
                pass
            elif (word in COLLOQUIAL_UNITS and not cur.has_tens and cur.pending is not None
                  and 2 <= cur.pending <= 9):
                cur.group += cur.pending * 10
                cur.has_tens = True
            else:
                flush()
            cur.pending = digit
            cur.started = True
        elif word in ("mươi", "mười"):
            if word == "mười" and cur.pending is not None:
                flush()
            elif cur.has_tens:                  # "hai mươi ba mươi": "ba" belongs to a new number
                carried, cur.pending = cur.pending, None
                flush()
                cur.pending = carried
            tens = 1 if word == "mười" else (cur.pending if cur.pending is not None else 1)
            cur.group += tens * 10
            cur.pending = None
            cur.has_tens = True
            cur.started = True
        elif word == "trăm":
            if cur.group % 1000 >= 100:
                flush()
            cur.group += (cur.pending if cur.pending is not None else 1) * 100
            cur.pending = None
            cur.has_tens = False
            cur.started = True
        elif word in BIG_MULTIPLIERS:
            amount = cur.group + (cur.pending or 0)
            cur.total += (amount or 1) * BIG_MULTIPLIERS[word]
            cur.group, cur.pending, cur.has_tens = 0, None, False
            cur.started = True
        # "linh", "lẻ" (một trăm linh năm): just filler words
    flush()
    return numbers


def edit_distance(ref: list, hyp: list) -> int:
    prev = list(range(len(hyp) + 1))
    for i, r in enumerate(ref, 1):
        cur = [i] + [0] * len(hyp)
        for j, h in enumerate(hyp, 1):
            cur[j] = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (r != h))
        prev = cur
    return prev[-1]


def wer(reference: str, hypothesis: str) -> float:
    ref, hyp = tokens(reference), tokens(hypothesis)
    return edit_distance(ref, hyp) / max(len(ref), 1)


def cer(reference: str, hypothesis: str) -> float:
    ref, hyp = normalize(reference), normalize(hypothesis)
    return edit_distance(list(ref), list(hyp)) / max(len(ref), 1)


def key_terms_hit(key_terms: list[list[str]], hypothesis: str) -> tuple[int, list[str]]:
    """Number of key phrases heard correctly + the list of missed phrases (first spelling of each)."""
    compact = normalize(hypothesis).replace(" ", "")
    missed = [variants[0] for variants in key_terms
              if not any(normalize(v).replace(" ", "") in compact for v in variants)]
    return len(key_terms) - len(missed), missed
