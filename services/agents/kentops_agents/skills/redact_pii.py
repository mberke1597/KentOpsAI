"""Deterministic PII Redaction skill (KVKK compliance).

Never delegated to an LLM: 100% deterministic, fast (~1ms), immune to prompt injection.
Masks:
- Valid Turkish National ID (T.C. Kimlik No — 11 digits with checksum validation)
- Turkish IBAN (TR + 24 digits)
- Turkish mobile/landline phone numbers
- Email addresses
- IPv4 addresses
- Turkish license plates (e.g., 34 ABC 1234)
"""

from __future__ import annotations

import re
from dataclasses import dataclass


@dataclass(frozen=True)
class RedactionResult:
    text: str
    redacted_count: int
    categories: dict[str, int]


def is_valid_tckn(digits: str) -> bool:
    """Validate 11-digit Turkish National ID (TCKN) checksum."""
    if len(digits) != 11 or not digits.isdigit() or digits[0] == "0":
        return False
    d = [int(ch) for ch in digits]
    d10 = ((sum(d[0:9:2]) * 7) - sum(d[1:8:2])) % 10
    d11 = sum(d[0:10]) % 10
    return d[9] == d10 and d[10] == d11


_TCKN_PATTERN = re.compile(r"(?<!\d)[1-9]\d{10}(?!\d)")

_PATTERNS: list[tuple[str, re.Pattern[str], str]] = [
    (
        "iban",
        re.compile(r"\bTR\d{2}(?:\s?\d{4}){5}\s?\d{2}\b", re.IGNORECASE),
        "[REDACTED_IBAN]",
    ),
    (
        "email",
        re.compile(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b"),
        "[REDACTED_EMAIL]",
    ),
    (
        "phone",
        re.compile(r"(?<!\d)(?:\+?90[\s-]?)?0?5\d{2}[\s-]?\d{3}[\s-]?\d{2}[\s-]?\d{2}(?!\d)"),
        "[REDACTED_PHONE]",
    ),
    (
        "ipv4",
        re.compile(r"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b"),
        "[REDACTED_IP]",
    ),
    (
        "plate",
        # The lookarounds keep ISO timestamps ("2026-12-11T07:30") from matching as a plate.
        re.compile(r"(?<![\w-])(?:0[1-9]|[1-7]\d|8[01])\s?[A-ZÇĞİÖŞÜ]{1,3}\s?\d{2,4}\b(?!:\d)"),
        "[REDACTED_PLATE]",
    ),
]


def redact_pii(text: str) -> RedactionResult:
    """Deterministically mask PII fields in text."""
    masked = text
    total = 0
    categories: dict[str, int] = {}

    for name, pattern, replacement in _PATTERNS:
        masked, count = pattern.subn(replacement, masked)
        if count > 0:
            total += count
            categories[name] = count

    tckn_count = 0

    def _replace_tckn(match: re.Match[str]) -> str:
        nonlocal tckn_count
        if is_valid_tckn(match.group(0)):
            tckn_count += 1
            return "[REDACTED_TCKN]"
        return match.group(0)

    masked = _TCKN_PATTERN.sub(_replace_tckn, masked)
    if tckn_count > 0:
        total += tckn_count
        categories["tckn"] = tckn_count

    return RedactionResult(text=masked, redacted_count=total, categories=categories)
