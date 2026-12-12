"""Deterministic Gitea Fix PR skill (GitOps remediation, contracts/gitea-pr.md).

Never delegated to an LLM. The skill:
1. Runs the Security Guard on the proposed change (BLOCKED -> GuardBlocked).
2. Applies a minimal, line-based edit to a kustomization.yaml (image tag) or a
   ConfigMap ``data:`` value; comments and formatting are preserved.
3. Opens a PR from an ``ai/fix-*`` branch on ``ibb/city-manifests``. The bot never
   writes to the base branch and never merges. Merging is the human approval.

Log and evidence text is PII-masked and always placed inside code fences.
"""

from __future__ import annotations

import base64
import logging
import os
import re
import time
from collections.abc import Callable
from typing import Any, Literal

import httpx
from pydantic import BaseModel, ConfigDict, model_validator

from kentops_agents.contracts import GuardClass, RootCauseResult
from kentops_agents.skills.redact_pii import redact_pii
from kentops_agents.skills.security_guard import validate_gitops_pr_change

log = logging.getLogger("kentops_agents.skills.gitea_fix_pr")

GITOPS_ROOT = "infra/city-manifests/"
DEFAULT_REPO = "ibb/city-manifests"
DEFAULT_BASE_BRANCH = "main"
DEFAULT_KENTOPS_BASE_URL = "http://kentops.localhost"
DEFAULT_GITEA_URL = "http://gitea-http.gitops.svc"
DEFAULT_PUBLIC_URL = "http://gitea.localhost"
BOT_LABEL = "kentops-ai"
BOT_LABEL_COLOR = "5319e7"
TEAM_LABEL_COLOR = "1d76db"
BRANCH_PREFIX = "ai/fix-"
BRANCH_TAIL_MAX = 40  # "<8 hex>-<slug>" must fit in 40 chars
SLUG_MAX = BRANCH_TAIL_MAX - 9  # 8 hex digits + "-"

_ID_RE = re.compile(r"^[a-z][a-z0-9-]*$")
_KEY_RE = re.compile(r"^[A-Za-z_][A-Za-z0-9_.-]*$")
_TEAM_RE = re.compile(r"^[a-z0-9][a-z0-9-]*$")
_PLAIN_SCALAR_RE = re.compile(r"^[A-Za-z0-9._/-]+$")


class ChangeError(Exception):
    """The requested edit cannot be applied safely to the current file content."""


class GuardBlocked(Exception):
    """The Security Guard rejected the proposed GitOps change."""


class HttpCallError(Exception):
    """Non-retryable or exhausted HTTP failure. Carries no headers or tokens."""

    def __init__(self, method: str, what: str, status: int) -> None:
        super().__init__(f"{method} {what} -> HTTP {status}")
        self.method = method
        self.what = what
        self.status = status


class FixChange(BaseModel):
    """One minimal, single-concern change to a GitOps manifest."""

    model_config = ConfigDict(frozen=True)

    kind: Literal["image_revert", "config_change"]
    service: str
    target_path: str
    team: str
    image: str | None = None
    from_tag: str | None = None
    to_tag: str | None = None
    key: str | None = None
    old_value: str | None = None
    new_value: str | None = None

    @model_validator(mode="after")
    def _check_fields(self) -> FixChange:
        if not _ID_RE.match(self.service):
            raise ValueError("service must be a lower-case identifier")
        if not _TEAM_RE.match(self.team):
            raise ValueError("team must be a lower-case identifier")
        if self.kind == "image_revert":
            if not (self.image and self.from_tag and self.to_tag):
                raise ValueError("image_revert needs image, from_tag and to_tag")
            if self.from_tag == self.to_tag:
                raise ValueError("from_tag and to_tag must differ")
        else:
            if not (
                self.key and self.old_value is not None and self.new_value is not None
            ):
                raise ValueError("config_change needs key, old_value and new_value")
            if not _KEY_RE.match(self.key):
                raise ValueError("config key has invalid characters")
            if self.old_value == self.new_value:
                raise ValueError("old_value and new_value must differ")
        return self


class FixPrResult(BaseModel):
    repo: str
    number: int
    url: str
    branch: str
    title: str
    service: str
    change_summary: str
    kind: str
    created: bool


# ---------------------------------------------------------------------------
# Naming and text builders
# ---------------------------------------------------------------------------


def build_branch_name(incident_id: str, change: FixChange) -> str:
    """Return ``ai/fix-<8 hex>-<slug>``; the part after the prefix is <= 40 chars."""
    short = incident_id.replace("-", "").lower()[:8]
    if not re.fullmatch(r"[0-9a-f]{8}", short):
        raise ValueError("incident id must start with 8 hex digits")
    if change.kind == "image_revert":
        slug = "image-revert"
    else:
        assert change.key is not None
        slug = "config-" + re.sub(r"[^a-z0-9]+", "-", change.key.lower()).strip("-")
    slug = slug[:SLUG_MAX].rstrip("-")
    return f"{BRANCH_PREFIX}{short}-{slug}"


def change_summary(change: FixChange) -> str:
    if change.kind == "image_revert":
        return f"image tag {change.from_tag} -> {change.to_tag}"
    return f"{change.key} {change.old_value} -> {change.new_value}"


def build_title(change: FixChange, incident_number: int) -> str:
    if change.kind == "image_revert":
        short = f"image {change.from_tag} -> {change.to_tag} geri al"
    else:
        short = f"{change.key} {change.old_value} -> {change.new_value}"
    return f"[KentOps AI] {change.service}: {short} (INC-{incident_number:04d})"


def incident_url(base_url: str, incident_id: str) -> str:
    return f"{base_url.rstrip('/')}/operator/incidents/{incident_id}"


def _mask(text: str) -> str:
    return redact_pii(text).text


def _fence(content: str, lang: str = "") -> str:
    """Wrap content in a code fence longer than any backtick run inside it."""
    longest = max((len(m) for m in re.findall(r"`+", content)), default=0)
    fence = "`" * max(3, longest + 1)
    return f"{fence}{lang}\n{content}\n{fence}"


def build_body(
    root_cause: RootCauseResult, change: FixChange, incident_url: str
) -> str:
    """Turkish PR body with the seven headings of contracts/gitea-pr.md, in order."""
    confidence = round(root_cause.confidence * 100)
    summary = _mask(root_cause.plain_summary_tr or root_cause.hypothesis)
    services = ", ".join(root_cause.affected_services) or change.service

    out: list[str] = []
    out.append("## Özet")
    out.append(summary)
    out.append(f"Etkilenen servisler: {services}")
    if root_cause.needs_review:
        out.append("Bu analiz için insan incelemesi gerekli.")
    out.append("")

    out.append(f"## Kök neden (güven %{confidence})")
    out.append(_mask(root_cause.hypothesis))
    out.append(f"Kategori: {root_cause.root_cause_category}")
    out.append("")

    out.append("## Kanıtlar")
    if not root_cause.evidence:
        out.append("Kanıt kaydı yok.")
    for item in root_cause.evidence:
        query = _mask(item.query) if item.query else "(sorgu yok)"
        excerpt = _mask(item.summary)
        out.append(f"**{item.evidence_id}** ({item.layer}, {_mask(item.source)})")
        out.append("Sorgu:")
        out.append(_fence(query))
        out.append("Alıntı (maskelenmiş):")
        out.append(_fence(excerpt))
        out.append("")

    out.append("## Değişiklik")
    out.append(f"- Tür: `{change.kind}`")
    out.append(f"- Servis: `{change.service}` (ekip: `{change.team}`)")
    out.append(f"- Dosya: `{change.target_path}`")
    out.append(f"- Fark: {change_summary(change)}")
    out.append("")

    out.append("## Doğrulama adımları")
    out.append(f"- Argo CD uygulaması `{change.service}` Synced ve Healthy olmalı.")
    out.append(
        f"- `{change.service}` hata oranı ve gecikme metrikleri olay öncesi "
        "seviyeye dönmeli."
    )
    out.append("- İlgili servis loglarında son 10 dakikada yeni hata olmamalı.")
    out.append("")

    out.append("## Geri alma")
    out.append("- PR merge edilmeden kapatılırsa hiçbir değişiklik uygulanmaz.")
    out.append(
        "- Merge edildiyse ters bir revert commit'i açılır; Argo CD değişikliği "
        "geri senkronize eder."
    )
    out.append("")

    out.append("## Olay")
    out.append(incident_url)
    out.append("")
    out.append("Bu PR KentOps AI tarafından oluşturuldu. Merge insan onayı gerektirir.")
    return "\n".join(out) + "\n"


# ---------------------------------------------------------------------------
# Deterministic minimal text edit (no YAML library; comments preserved)
# ---------------------------------------------------------------------------

_NAME_RE = re.compile(
    r"^(?P<pre>\s*(?:-\s+)?)name:[ \t]*(?P<val>[^#]*?)[ \t]*(?:#.*)?$"
)
_NEWTAG_RE = re.compile(
    r"^(?P<pre>\s*(?:-\s+)?)newTag:[ \t]*(?P<q>[\"']?)(?P<val>[^\"'\s#]*)(?P=q)"
    r"(?P<post>[ \t]*(?:#.*)?)$"
)
_LIST_ITEM_RE = re.compile(r"^\s*-(\s|$)")
_DATA_KEY_RE = re.compile(
    r"^(?P<ind>[ \t]*)(?P<key>[^\s#:'\"][^:]*?):(?P<gap>[ \t]*)(?P<q>[\"']?)"
    r"(?P<val>.*?)(?P=q)(?P<post>[ \t]*(?:#.*)?)$"
)


def _unquote(value: str) -> str:
    value = value.strip()
    if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
        return value[1:-1]
    return value


def _block_bounds(lines: list[str], header: str) -> tuple[int, int] | None:
    """Return (first_child_index, end_index) of a top-level ``<header>:`` block."""
    head_re = re.compile(rf"^{header}:[ \t]*(?:#.*)?$")
    starts = [i for i, line in enumerate(lines) if head_re.match(line.rstrip("\r\n"))]
    if not starts:
        return None
    if len(starts) > 1:
        raise ChangeError(f"'{header}:' birden fazla kez geçiyor")
    start = starts[0]
    end = start + 1
    while end < len(lines):
        s = lines[end].rstrip("\r\n")
        if s and not s[0].isspace() and not s.startswith("#"):
            break
        end += 1
    return start + 1, end


def _check_scalar(value: str, quoted: bool) -> None:
    if "\n" in value or "\r" in value:
        raise ChangeError("yeni değer satır sonu içeremez")
    if quoted:
        if any(q in value for q in "\"'"):
            raise ChangeError("yeni değer tırnak karakteri içeremez")
        return
    if not _PLAIN_SCALAR_RE.match(value):
        raise ChangeError(
            "tırnaksız YAML değeri için yalnızca [A-Za-z0-9._/-] kullanılabilir"
        )


def _split_line(raw: str) -> tuple[str, str]:
    body = raw.rstrip("\r\n")
    return body, raw[len(body) :]


def _apply_image_revert(lines: list[str], change: FixChange) -> list[str]:
    bounds = _block_bounds(lines, "images")
    if bounds is None:
        raise ChangeError("'images:' bloğu bulunamadı")
    start, end = bounds

    entries: list[dict[str, Any]] = []
    current: dict[str, Any] | None = None
    for idx in range(start, end):
        body, _ = _split_line(lines[idx])
        if _LIST_ITEM_RE.match(body):
            current = {}
            entries.append(current)
        if current is None:
            continue
        name_match = _NAME_RE.match(body)
        if name_match and "name" not in current:
            current["name"] = _unquote(name_match.group("val"))
        tag_match = _NEWTAG_RE.match(body)
        if tag_match and "tag" not in current:
            current["tag"] = (idx, tag_match)

    matches = [e for e in entries if e.get("name") == change.image]
    if len(matches) != 1:
        raise ChangeError(
            f"images listesinde '{change.image}' tam olarak bir kez bulunmalı"
        )
    entry = matches[0]
    if "tag" not in entry:
        raise ChangeError("newTag alanı bulunamadı")
    idx, tag = entry["tag"]
    if tag.group("val") != change.from_tag:
        raise ChangeError(
            f"mevcut newTag '{tag.group('val')}' beklenen '{change.from_tag}' değil"
        )
    assert change.to_tag is not None
    _check_scalar(change.to_tag, quoted=bool(tag.group("q")))
    body, ending = _split_line(lines[idx])
    # Replace only the scalar span; key, spacing, quotes and comments stay as-is.
    lines[idx] = (
        body[: tag.start("val")] + change.to_tag + body[tag.end("val") :] + ending
    )
    return lines


def _apply_config_change(lines: list[str], change: FixChange) -> list[str]:
    bounds = _block_bounds(lines, "data")
    if bounds is None:
        raise ChangeError("'data:' bloğu bulunamadı")
    start, end = bounds

    child_indent: str | None = None
    for idx in range(start, end):
        body, _ = _split_line(lines[idx])
        if body.strip() and not body.lstrip().startswith("#"):
            child_indent = body[: len(body) - len(body.lstrip(" \t"))]
            break
    if child_indent is None:
        raise ChangeError("'data:' bloğu boş")

    found: list[tuple[int, re.Match[str]]] = []
    for idx in range(start, end):
        body, _ = _split_line(lines[idx])
        match = _DATA_KEY_RE.match(body)
        if not match or match.group("ind") != child_indent:
            continue
        if match.group("key") == change.key:
            found.append((idx, match))

    if len(found) != 1:
        raise ChangeError(f"data içinde '{change.key}' tam olarak bir kez bulunmalı")
    idx, match = found[0]
    quoted = match.group("q")
    if match.group("val") != change.old_value:
        raise ChangeError(
            f"mevcut değer '{match.group('val')}' beklenen '{change.old_value}' değil"
        )
    if not quoted and match.group("val").startswith(("|", ">")):
        raise ChangeError("blok skaler değerler desteklenmiyor")
    assert change.new_value is not None
    _check_scalar(change.new_value, quoted=bool(quoted))

    body, ending = _split_line(lines[idx])
    old_val = match.group("val")
    value_start = match.start("val")
    value_end = value_start + len(old_val)
    lines[idx] = body[:value_start] + change.new_value + body[value_end:] + ending
    return lines


def apply_change(text: str, change: FixChange) -> str:
    """Apply one change to manifest text. Raises ChangeError on any mismatch."""
    lines = text.splitlines(keepends=True)
    if change.kind == "image_revert":
        lines = _apply_image_revert(lines, change)
    elif change.kind == "config_change":
        lines = _apply_config_change(lines, change)
    else:  # pragma: no cover - guarded by the Literal type
        raise ChangeError(f"desteklenmeyen değişiklik türü: {change.kind}")
    return "".join(lines)


# ---------------------------------------------------------------------------
# HTTP helpers
# ---------------------------------------------------------------------------


def _call(
    http: httpx.Client,
    method: str,
    url: str,
    *,
    what: str,
    headers: dict[str, str],
    expected: set[int],
    sleep: Callable[[float], None],
    json: Any = None,
    params: dict[str, Any] | None = None,
    attempts: int = 3,
    base_delay: float = 0.5,
) -> httpx.Response:
    """Send a request; retry transport errors, 429 and 5xx with exponential backoff."""
    for attempt in range(1, attempts + 1):
        delay = base_delay * (2 ** (attempt - 1))
        try:
            resp = http.request(method, url, headers=headers, json=json, params=params)
        except httpx.TransportError as exc:
            if attempt >= attempts:
                raise
            log.warning(
                "%s %s transport error (%s); retry in %.1fs",
                method,
                what,
                type(exc).__name__,
                delay,
            )
            sleep(delay)
            continue
        if resp.status_code in expected:
            return resp
        transient = resp.status_code == 429 or resp.status_code >= 500
        if transient and attempt < attempts:
            log.warning(
                "%s %s -> HTTP %d; retry in %.1fs",
                method,
                what,
                resp.status_code,
                delay,
            )
            sleep(delay)
            continue
        raise HttpCallError(method, what, resp.status_code)
    raise AssertionError("unreachable")


def _json_dict(resp: httpx.Response) -> dict[str, Any]:
    try:
        data = resp.json()
    except ValueError:
        return {}
    return data if isinstance(data, dict) else {}


# ---------------------------------------------------------------------------
# Gitea client
# ---------------------------------------------------------------------------


class GiteaFixPrClient:
    """Opens GitOps fix PRs through the Gitea REST API v1 with the bot token."""

    def __init__(
        self,
        base_url: str,
        token: str,
        repo: str = DEFAULT_REPO,
        base_branch: str = DEFAULT_BASE_BRANCH,
        http: httpx.Client | None = None,
        sleep: Callable[[float], None] = time.sleep,
        kentops_base_url: str = DEFAULT_KENTOPS_BASE_URL,
        public_url: str = DEFAULT_PUBLIC_URL,
    ) -> None:
        if not token:
            raise ValueError("Gitea bot token is required")
        self._base_url = base_url.rstrip("/")
        self._token = token
        self._repo = repo
        self._base_branch = base_branch
        self._http = http if http is not None else httpx.Client(timeout=10.0)
        self._sleep = sleep
        self._kentops_base_url = kentops_base_url.rstrip("/")
        self._public_url = public_url.rstrip("/")
        self._headers = {
            "Authorization": f"token {token}",
            "Accept": "application/json",
        }

    def __repr__(self) -> str:
        return f"GiteaFixPrClient(base_url={self._base_url!r}, repo={self._repo!r})"

    @classmethod
    def from_env(cls) -> GiteaFixPrClient:
        token = os.environ.get("GITEA_BOT_TOKEN", "")
        if not token:
            raise RuntimeError("GITEA_BOT_TOKEN is not set")
        base_url = os.environ.get("GITEA_URL", DEFAULT_GITEA_URL)
        public = os.environ.get("GITEA_PUBLIC_URL", DEFAULT_PUBLIC_URL)
        return cls(base_url=base_url, token=token, public_url=public)

    def _pr_url(self, pr: dict[str, Any]) -> str:
        # Gitea builds html_url from the request host; the contract wants the public URL (gitea.localhost).
        return f"{self._public_url}/{self._repo}/pulls/{pr['number']}"

    # -- low level ---------------------------------------------------------

    def _api(
        self,
        method: str,
        path: str,
        *,
        expected: set[int],
        json: Any = None,
        params: dict[str, Any] | None = None,
    ) -> httpx.Response:
        return _call(
            self._http,
            method,
            f"{self._base_url}/api/v1{path}",
            what=path,
            headers=self._headers,
            expected=expected,
            sleep=self._sleep,
            json=json,
            params=params,
        )

    def _repo_path(self, suffix: str = "") -> str:
        return f"/repos/{self._repo}{suffix}"

    def _read_file(self, path: str, ref: str) -> tuple[str, str]:
        resp = self._api(
            "GET",
            self._repo_path(f"/contents/{path}"),
            expected={200},
            params={"ref": ref},
        )
        data = _json_dict(resp)
        raw = str(data.get("content", "")).replace("\n", "")
        text = base64.b64decode(raw).decode("utf-8")
        return text, str(data.get("sha", ""))

    def _create_branch(self, branch: str) -> bool:
        """Return True when created, False when it already existed (409)."""
        resp = self._api(
            "POST",
            self._repo_path("/branches"),
            expected={201, 409},
            json={"new_branch_name": branch, "old_ref_name": self._base_branch},
        )
        return resp.status_code == 201

    def _find_open_pr(self, branch: str) -> dict[str, Any] | None:
        resp = self._api(
            "GET",
            self._repo_path("/pulls"),
            expected={200},
            params={"state": "open", "limit": 50},
        )
        data = resp.json()
        for item in data if isinstance(data, list) else []:
            if isinstance(item, dict) and (item.get("head") or {}).get("ref") == branch:
                return item
        return None

    def _ensure_labels(self, names: list[tuple[str, str]]) -> list[int]:
        resp = self._api(
            "GET", self._repo_path("/labels"), expected={200}, params={"limit": 200}
        )
        data = resp.json()
        existing = {
            str(item.get("name")): int(item["id"])
            for item in (data if isinstance(data, list) else [])
            if isinstance(item, dict) and "id" in item
        }
        ids: list[int] = []
        for name, color in names:
            if name in existing:
                ids.append(existing[name])
                continue
            created = self._api(
                "POST",
                self._repo_path("/labels"),
                expected={201},
                json={"name": name, "color": color, "description": "KentOps AI"},
            )
            ids.append(int(_json_dict(created)["id"]))
        return ids

    # -- public ------------------------------------------------------------

    def open_fix_pr(
        self,
        root_cause: RootCauseResult,
        change: FixChange,
        incident_number: int,
    ) -> FixPrResult:
        """Open or reuse the fix PR. Never writes to the base branch."""
        rel_path = change.target_path.replace("\\", "/")
        if rel_path.startswith("/") or ".." in rel_path.split("/"):
            raise GuardBlocked("Hedef yol repo kökünün dışına çıkamaz.")
        guard, reason = validate_gitops_pr_change(
            f"{GITOPS_ROOT}{rel_path}", change.kind
        )
        if guard is GuardClass.BLOCKED:
            raise GuardBlocked(reason)

        branch = build_branch_name(root_cause.incident_id, change)
        title = build_title(change, incident_number)
        summary = change_summary(change)

        existing = self._find_open_pr(branch)
        if existing is not None:
            log.info("fix PR already open on %s", branch)
            return FixPrResult(
                repo=self._repo,
                number=int(existing["number"]),
                url=self._pr_url(existing),
                branch=branch,
                title=title,
                service=change.service,
                change_summary=summary,
                kind=change.kind,
                created=False,
            )

        base_text, base_sha = self._read_file(rel_path, self._base_branch)
        new_text = apply_change(base_text, change)
        sha = base_sha
        if not self._create_branch(branch):
            # Branch left over from an earlier attempt: edit its current content.
            branch_text, sha = self._read_file(rel_path, branch)
            new_text = apply_change(branch_text, change)

        self._api(
            "PUT",
            self._repo_path(f"/contents/{rel_path}"),
            expected={200, 201},
            json={
                "content": base64.b64encode(new_text.encode("utf-8")).decode("ascii"),
                "sha": sha,
                "branch": branch,
                "message": f"KentOps AI: {title}",
            },
        )

        label_ids = self._ensure_labels(
            [(BOT_LABEL, BOT_LABEL_COLOR), (f"team/{change.team}", TEAM_LABEL_COLOR)]
        )
        url = incident_url(self._kentops_base_url, root_cause.incident_id)
        body = build_body(root_cause, change, url)
        resp = self._api(
            "POST",
            self._repo_path("/pulls"),
            expected={201},
            json={
                "head": branch,
                "base": self._base_branch,
                "title": title,
                "body": body,
                "labels": label_ids,
            },
        )
        data = _json_dict(resp)
        return FixPrResult(
            repo=self._repo,
            number=int(data["number"]),
            url=self._pr_url(data),
            branch=branch,
            title=title,
            service=change.service,
            change_summary=summary,
            kind=change.kind,
            created=True,
        )


def register_with_bff(
    bff_url: str,
    agent_name: str,
    internal_token: str | None,
    incident_id: str,
    result: FixPrResult,
    *,
    http: httpx.Client | None = None,
    sleep: Callable[[float], None] = time.sleep,
) -> dict[str, Any] | None:
    """Report the opened PR to the BFF. A 404 or connection failure is non-fatal."""
    headers = {"X-KentOps-Agent": agent_name}
    if internal_token:
        headers["X-KentOps-Internal-Token"] = internal_token
    path = f"/internal/incidents/{incident_id}/fix-prs"
    body = {
        "repo": result.repo,
        "number": result.number,
        "url": result.url,
        "branch": result.branch,
        "title": result.title,
        "service": result.service,
        "changeSummary": result.change_summary,
        "kind": result.kind,
    }

    def _send(client: httpx.Client) -> dict[str, Any] | None:
        try:
            resp = _call(
                client,
                "POST",
                f"{bff_url.rstrip('/')}{path}",
                what=path,
                headers=headers,
                expected={200, 201, 202, 204},
                sleep=sleep,
                json=body,
            )
        except HttpCallError as exc:
            if exc.status == 404:
                log.warning(
                    "BFF %s not available yet (404); PR #%d not registered",
                    path,
                    result.number,
                )
                return None
            raise
        except httpx.TransportError as exc:
            log.warning(
                "BFF unreachable (%s); PR #%d not registered",
                type(exc).__name__,
                result.number,
            )
            return None
        return _json_dict(resp)

    if http is not None:
        return _send(http)
    with httpx.Client(timeout=10.0) as client:
        return _send(client)
