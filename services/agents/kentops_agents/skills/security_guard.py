"""Deterministic Security Guard skill (Commands + GitOps PR Validation).

Never delegated to an LLM.
1. Classifies runbook diagnostic/remediation commands (ALLOWED / NEEDS_APPROVAL / BLOCKED).
2. Validates GitOps Fix PR proposals per plan.md §5.6 (only infra/city-manifests/**
   kustomization.yaml or configmap changes; never deletes resources or touches app code).
"""

from __future__ import annotations

import re

from kentops_agents.contracts import GuardClass

_BLOCKED_PATTERNS: list[tuple[re.Pattern[str], str]] = [
    (re.compile(r"\bkubectl\s+delete\b", re.IGNORECASE), "Silme komutu (kubectl delete) tamamen engellidir."),
    (re.compile(r"\bdrop\s+(table|database|schema)\b", re.IGNORECASE), "Veritabani DROP komutu tamamen engellidir."),
    (re.compile(r"\btruncate\s+table\b", re.IGNORECASE), "TRUNCATE TABLE komutu tamamen engellidir."),
    (re.compile(r"\brm\s+-rf\b", re.IGNORECASE), "Yikici dosya silme (rm -rf) tamamen engellidir."),
    (re.compile(r"\bflushall\b|\bflushdb\b", re.IGNORECASE), "Redis toplu temizleme engellidir."),
    (re.compile(r"--all-namespaces", re.IGNORECASE), "Tum namespace'leri etkileyen toplu islem engellidir."),
    (re.compile(r"\s-A\b"), "Tum namespace'leri etkileyen -A bayragi engellidir."),
]

_ALLOWED_PATTERNS: list[tuple[re.Pattern[str], str]] = [
    (re.compile(r"^kubectl\s+(get|describe|logs|top)\b", re.IGNORECASE), "Salt-okunur Kubernetes tanilama komutu."),
    (re.compile(r"^curl\s+.*(/healthz|/readyz|/metrics)\b", re.IGNORECASE), "Salt-okunur saglik/metrik kontrolu."),
    (re.compile(r"^openssl\s+s_client\b", re.IGNORECASE), "Salt-okunur TLS sertifika zinciri kontrolu."),
    (re.compile(r"^pg_stat_activity\b|^SELECT\s+count\(\*\)\s+FROM\s+pg_stat_activity\b", re.IGNORECASE), "Salt-okunur DB havuz sorgusu."),
]

_APPROVAL_PATTERNS: list[tuple[re.Pattern[str], str]] = [
    (re.compile(r"^kubectl\s+rollout\s+(undo|restart)\b", re.IGNORECASE), "Deployment degisikligi: operator onayi (veya GitOps PR merge) zorunlu."),
    (re.compile(r"^kubectl\s+scale\b", re.IGNORECASE), "Olcekleme degisikligi: operator onayi zorunlu."),
    (re.compile(r"^kubectl\s+apply\b|^kubectl\s+patch\b", re.IGNORECASE), "Konfigurasyon degisikligi: operator onayi zorunlu."),
]


def classify_command(command: str) -> tuple[GuardClass, str]:
    """Deterministically classify a command against blocklist, allowlist, and approval rules."""
    cmd = command.strip()
    for pattern, reason in _BLOCKED_PATTERNS:
        if pattern.search(cmd):
            return GuardClass.BLOCKED, reason

    for pattern, reason in _ALLOWED_PATTERNS:
        if pattern.search(cmd):
            return GuardClass.ALLOWED, reason

    for pattern, reason in _APPROVAL_PATTERNS:
        if pattern.search(cmd):
            return GuardClass.NEEDS_APPROVAL, reason

    return GuardClass.NEEDS_APPROVAL, "Bilinmeyen veya durum degistirebilecek komut: operator onayi zorunlu."


def validate_gitops_pr_change(target_path: str, kind: str) -> tuple[GuardClass, str]:
    """Validate that an AI-proposed GitOps PR stays strictly within plan.md §5.6 bounds."""
    norm = target_path.replace("\\", "/").lstrip("/")
    if not norm.startswith("infra/city-manifests/"):
        return (
            GuardClass.BLOCKED,
            "GitOps PR yalnizca infra/city-manifests/** altindaki dosyalari degistirebilir.",
        )
    allowed_files = ("kustomization.yaml", "kustomization.yml", "configmap.yaml", "configmap.yml")
    if not norm.lower().endswith(allowed_files):
        return (
            GuardClass.BLOCKED,
            "Yalnizca kustomization.yaml (image tag) ve configmap dosyalari degistirilebilir.",
        )
    if kind not in {"image_revert", "config_change", "scale"}:
        return (
            GuardClass.BLOCKED,
            f"Izin verilmeyen PR degisiklik turu: {kind}",
        )
    return (
        GuardClass.NEEDS_APPROVAL,
        "GitOps PR kurallarina uygun; insan merge onayi ile Argo CD tarafindan uygulanir.",
    )
