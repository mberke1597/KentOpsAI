"""Defensive parsing of the model's JSON answer and the fallback used when no usable answer exists."""

from __future__ import annotations

import json
import math
import re
from dataclasses import dataclass
from typing import Any

FALLBACK_HYPOTHESIS = "Automatic analysis could not be produced; manual investigation is required."
FALLBACK_SUMMARY_TR = "Otomatik analiz üretilemedi; olay bir operatör tarafından incelenmelidir."
FALLBACK_CONFIDENCE = 0.2

_FENCE = re.compile(r"```(?:json)?\s*(.*?)```", re.DOTALL | re.IGNORECASE)


@dataclass(frozen=True)
class AnalysisResult:
    hypothesis: str
    plain_summary_tr: str
    confidence: float
    needs_review: bool
    fallback: bool


def extract_json_object(text: str) -> dict[str, Any] | None:
    candidate = text.strip()
    fenced = _FENCE.search(candidate)
    if fenced:
        candidate = fenced.group(1).strip()
    start = candidate.find("{")
    end = candidate.rfind("}")
    if start == -1 or end <= start:
        return None
    try:
        obj = json.loads(candidate[start : end + 1])
    except ValueError:
        return None
    return obj if isinstance(obj, dict) else None


def _non_empty_str(value: object) -> str | None:
    if isinstance(value, str) and value.strip():
        return value.strip()
    return None


def parse_analysis(text: str, review_threshold: float) -> AnalysisResult | None:
    obj = extract_json_object(text)
    if obj is None:
        return None
    hypothesis = _non_empty_str(obj.get("hypothesis"))
    summary = _non_empty_str(obj.get("plainSummaryTr"))
    raw_conf = obj.get("confidence")
    if hypothesis is None or summary is None:
        return None
    if isinstance(raw_conf, bool) or not isinstance(raw_conf, int | float) or not math.isfinite(raw_conf):
        return None
    confidence = min(1.0, max(0.0, float(raw_conf)))
    return AnalysisResult(
        hypothesis=hypothesis,
        plain_summary_tr=summary,
        confidence=confidence,
        needs_review=confidence < review_threshold,
        fallback=False,
    )


def fallback_analysis() -> AnalysisResult:
    return AnalysisResult(
        hypothesis=FALLBACK_HYPOTHESIS,
        plain_summary_tr=FALLBACK_SUMMARY_TR,
        confidence=FALLBACK_CONFIDENCE,
        needs_review=True,
        fallback=True,
    )
