from __future__ import annotations

import base64
import hashlib
import json
import logging
from datetime import UTC, datetime
from typing import Any

import httpx
import pytest

from kentops_agents.contracts import EvidenceItem, RootCauseResult
from kentops_agents.skills.gitea_fix_pr import (
    ChangeError,
    FixChange,
    FixPrResult,
    GiteaFixPrClient,
    GuardBlocked,
    apply_change,
    build_body,
    build_branch_name,
    build_title,
    register_with_bff,
)

INCIDENT_ID = "3f6b1d8e-5a1c-4c52-9a35-2d7f1e9a0b11"
TOKEN = "test-bot-token-value"
REPO_PREFIX = "/api/v1/repos/ibb/city-manifests"

KUSTOMIZATION = """\
# stub-odeme overlay
apiVersion: kustomize.config.k8s.io/v1beta1
kind: Kustomization
resources:
  - ../base
images:
  - name: kentops/stub-odeme
    newTag: 1.4.2   # son surum
  - name: kentops/other
    newTag: "2.0.0"
"""

KUSTOMIZATION_QUOTED = KUSTOMIZATION.replace("newTag: 1.4.2", 'newTag: "1.4.2"')

CONFIGMAP = """\
apiVersion: v1
kind: ConfigMap
metadata:
  name: otopark-config
data:
  DB_POOL_MAX: "20"   # havuz boyutu
  LOG_LEVEL: info
"""

CONFIGMAP_UNQUOTED = CONFIGMAP.replace('"20"', "20")

IMAGE_CHANGE = FixChange(
    kind="image_revert",
    service="odeme-api",
    target_path="stub-odeme/kustomization.yaml",
    team="odeme",
    image="kentops/stub-odeme",
    from_tag="1.4.2",
    to_tag="1.4.1",
)

CONFIG_CHANGE = FixChange(
    kind="config_change",
    service="otopark-api",
    target_path="otopark/configmap.yaml",
    team="otopark",
    key="DB_POOL_MAX",
    old_value="20",
    new_value="50",
)


def _root_cause(**overrides: Any) -> RootCauseResult:
    evidence = EvidenceItem(
        evidence_id="ev-1",
        layer="app_log",
        source="loki",
        timestamp=datetime(2026, 12, 12, 10, 0, tzinfo=UTC),
        summary=(
            "Hata: TCKN 10000000146, mail ali.veli@ibb.istanbul, "
            "istemci 10.0.0.5 uzerinden geldi"
        ),
        query='{app="odeme-api"} |= "error"',
    )
    data: dict[str, Any] = {
        "incident_id": INCIDENT_ID,
        "affected_services": ["odeme-api"],
        "hypothesis": "odeme-api 1.4.2 surumu hata oranini artirdi.",
        "plain_summary_tr": "Yeni surum sonrasi hatalar basladi.",
        "confidence": 0.82,
        "needs_review": False,
        "evidence": [evidence],
    }
    data.update(overrides)
    return RootCauseResult(**data)


def _sha(text: str) -> str:
    return hashlib.sha1(text.encode("utf-8")).hexdigest()


class FakeGitea:
    """In-memory Gitea REST v1 subset: contents, branches, pulls, labels."""

    def __init__(self, files: dict[str, str]) -> None:
        self.branches: dict[str, dict[str, str]] = {"main": dict(files)}
        self.prs: list[dict[str, Any]] = []
        self.labels: dict[str, int] = {}
        self.requests: list[tuple[str, str, Any]] = []
        self._next_pr = 7
        self._next_label = 100

    def handle(self, request: httpx.Request) -> httpx.Response:
        path = request.url.path
        body = json.loads(request.content) if request.content else None
        self.requests.append((request.method, path, body))
        rel = path[len(REPO_PREFIX) :]

        if request.method == "GET" and rel == "/pulls":
            return httpx.Response(
                200, json=[p for p in self.prs if p["state"] == "open"]
            )
        if request.method == "POST" and rel == "/pulls":
            number = self._next_pr
            self._next_pr += 1
            pr = {
                "number": number,
                "html_url": f"http://gitea.test/ibb/city-manifests/pulls/{number}",
                "state": "open",
                "head": {"ref": body["head"]},
                "title": body["title"],
                "body": body["body"],
                "labels": body["labels"],
            }
            self.prs.append(pr)
            return httpx.Response(201, json=pr)
        if rel == "/labels" and request.method == "GET":
            return httpx.Response(
                200, json=[{"id": i, "name": n} for n, i in self.labels.items()]
            )
        if rel == "/labels" and request.method == "POST":
            lid = self._next_label
            self._next_label += 1
            self.labels[body["name"]] = lid
            return httpx.Response(201, json={"id": lid, "name": body["name"]})
        if rel == "/branches" and request.method == "POST":
            name = body["new_branch_name"]
            if name in self.branches:
                return httpx.Response(409, json={"message": "exists"})
            self.branches[name] = dict(self.branches[body["old_ref_name"]])
            return httpx.Response(201, json={"name": name})
        if rel.startswith("/contents/"):
            file_path = rel[len("/contents/") :]
            if request.method == "GET":
                ref = request.url.params.get("ref", "main")
                files = self.branches.get(ref, {})
                if file_path not in files:
                    return httpx.Response(404, json={"message": "not found"})
                text = files[file_path]
                encoded = base64.b64encode(text.encode("utf-8")).decode("ascii")
                chunked = "\n".join(
                    encoded[i : i + 60] for i in range(0, len(encoded), 60)
                )
                return httpx.Response(200, json={"content": chunked, "sha": _sha(text)})
            if request.method == "PUT":
                branch = body["branch"]
                if branch == "main" or not branch.startswith("ai/"):
                    return httpx.Response(403, json={"message": "forbidden"})
                current = self.branches[branch][file_path]
                if body["sha"] != _sha(current):
                    return httpx.Response(422, json={"message": "sha mismatch"})
                self.branches[branch][file_path] = base64.b64decode(
                    body["content"]
                ).decode("utf-8")
                return httpx.Response(200, json={"content": {"path": file_path}})
        return httpx.Response(
            404, json={"message": f"unhandled {request.method} {rel}"}
        )

    def writes(self) -> list[tuple[str, str, Any]]:
        return [r for r in self.requests if r[0] in {"POST", "PUT", "PATCH", "DELETE"}]


def _client(
    gitea: FakeGitea,
    sleeps: list[float] | None = None,
    handler: Any = None,
) -> GiteaFixPrClient:
    transport = httpx.MockTransport(handler or gitea.handle)
    return GiteaFixPrClient(
        base_url="http://gitea.test",
        token=TOKEN,
        http=httpx.Client(transport=transport),
        sleep=(sleeps if sleeps is not None else []).append,
    )


def _default_files() -> dict[str, str]:
    return {
        "stub-odeme/kustomization.yaml": KUSTOMIZATION,
        "otopark/configmap.yaml": CONFIGMAP,
    }


# ---------------------------------------------------------------------------
# apply_change
# ---------------------------------------------------------------------------


def test_image_revert_replaces_only_matching_tag_and_keeps_comments() -> None:
    out = apply_change(KUSTOMIZATION, IMAGE_CHANGE)
    assert "    newTag: 1.4.1   # son surum\n" in out
    assert '    newTag: "2.0.0"\n' in out
    assert out.replace("1.4.1", "1.4.2") == KUSTOMIZATION


def test_image_revert_keeps_quoting_style() -> None:
    out = apply_change(KUSTOMIZATION_QUOTED, IMAGE_CHANGE)
    assert 'newTag: "1.4.1"' in out
    assert "1.4.2" not in out


def test_image_revert_mismatch_raises() -> None:
    wrong = IMAGE_CHANGE.model_copy(update={"from_tag": "9.9.9"})
    with pytest.raises(ChangeError):
        apply_change(KUSTOMIZATION, wrong)


def test_image_revert_unknown_image_raises() -> None:
    missing = IMAGE_CHANGE.model_copy(update={"image": "kentops/nope"})
    with pytest.raises(ChangeError):
        apply_change(KUSTOMIZATION, missing)


def test_config_change_replaces_quoted_value_and_keeps_comment() -> None:
    out = apply_change(CONFIGMAP, CONFIG_CHANGE)
    assert '  DB_POOL_MAX: "50"   # havuz boyutu\n' in out
    assert "  LOG_LEVEL: info\n" in out


def test_config_change_unquoted_value() -> None:
    out = apply_change(CONFIGMAP_UNQUOTED, CONFIG_CHANGE)
    assert "  DB_POOL_MAX: 50   # havuz boyutu\n" in out


def test_config_change_mismatch_and_missing_key_raise() -> None:
    with pytest.raises(ChangeError):
        apply_change(CONFIGMAP, CONFIG_CHANGE.model_copy(update={"old_value": "21"}))
    with pytest.raises(ChangeError):
        apply_change(CONFIGMAP, CONFIG_CHANGE.model_copy(update={"key": "NOPE"}))


def test_config_change_refuses_value_that_breaks_quoting() -> None:
    with pytest.raises(ChangeError):
        apply_change(
            CONFIGMAP_UNQUOTED, CONFIG_CHANGE.model_copy(update={"new_value": "a: b"})
        )


def test_fix_change_validation() -> None:
    with pytest.raises(ValueError):
        FixChange(
            kind="image_revert", service="odeme-api", target_path="x", team="odeme"
        )
    with pytest.raises(ValueError):
        FixChange(
            kind="config_change",
            service="otopark-api",
            target_path="otopark/configmap.yaml",
            team="otopark",
            key="DB_POOL_MAX",
            old_value="20",
            new_value="20",
        )


# ---------------------------------------------------------------------------
# Naming, title, body
# ---------------------------------------------------------------------------


def test_branch_name_for_image_and_config() -> None:
    assert (
        build_branch_name(INCIDENT_ID, IMAGE_CHANGE) == "ai/fix-3f6b1d8e-image-revert"
    )
    assert (
        build_branch_name(INCIDENT_ID, CONFIG_CHANGE)
        == "ai/fix-3f6b1d8e-config-db-pool-max"
    )


def test_branch_name_slug_is_bounded_and_lowercase() -> None:
    long_key = FixChange(
        kind="config_change",
        service="otopark-api",
        target_path="otopark/configmap.yaml",
        team="otopark",
        key="VERY_LONG_CONFIG_KEY_NAME_" + "X" * 60,
        old_value="1",
        new_value="2",
    )
    name = build_branch_name(INCIDENT_ID, long_key)
    assert name.startswith("ai/fix-3f6b1d8e-config-")
    assert len(name[len("ai/fix-") :]) <= 40
    assert name == name.lower()


def test_title_format() -> None:
    assert (
        build_title(IMAGE_CHANGE, 42)
        == "[KentOps AI] odeme-api: image 1.4.2 -> 1.4.1 geri al (INC-0042)"
    )
    assert (
        build_title(CONFIG_CHANGE, 57)
        == "[KentOps AI] otopark-api: DB_POOL_MAX 20 -> 50 (INC-0057)"
    )


HEADINGS = [
    "## Özet",
    "## Kök neden (güven %82)",
    "## Kanıtlar",
    "## Değişiklik",
    "## Doğrulama adımları",
    "## Geri alma",
    "## Olay",
]


def test_body_has_headings_in_order_and_link() -> None:
    url = "http://kentops.localhost/operator/incidents/" + INCIDENT_ID
    body = build_body(_root_cause(), IMAGE_CHANGE, url)
    headings = [line for line in body.splitlines() if line.startswith("## ")]
    assert headings == HEADINGS
    assert url in body
    assert "insan incelemesi" not in body


def test_body_review_line_only_when_needs_review() -> None:
    url = "http://kentops.localhost/operator/incidents/" + INCIDENT_ID
    body = build_body(_root_cause(needs_review=True), IMAGE_CHANGE, url)
    assert "Bu analiz için insan incelemesi gerekli." in body


def test_body_masks_pii_and_fences_evidence() -> None:
    url = "http://kentops.localhost/operator/incidents/" + INCIDENT_ID
    body = build_body(_root_cause(), IMAGE_CHANGE, url)
    assert "10000000146" not in body
    assert "ali.veli@ibb.istanbul" not in body
    assert "10.0.0.5" not in body
    assert "[REDACTED_TCKN]" in body
    assert "[REDACTED_EMAIL]" in body
    assert "[REDACTED_IP]" in body
    assert '```\n{app="odeme-api"} |= "error"\n```' in body


def test_body_fence_survives_backticks_in_evidence() -> None:
    root = _root_cause()
    root.evidence[0].summary = "log ``` icinde ``` kod"
    body = build_body(
        root, IMAGE_CHANGE, "http://kentops.localhost/operator/incidents/x"
    )
    assert "````" in body


# ---------------------------------------------------------------------------
# open_fix_pr
# ---------------------------------------------------------------------------


def test_open_fix_pr_full_sequence_only_writes_ai_branch() -> None:
    gitea = FakeGitea(_default_files())
    client = _client(gitea)
    result = client.open_fix_pr(_root_cause(), IMAGE_CHANGE, 42)

    assert isinstance(result, FixPrResult)
    assert result.created is True
    assert result.number == 7
    assert result.branch == "ai/fix-3f6b1d8e-image-revert"
    assert result.url == "http://gitea.localhost/ibb/city-manifests/pulls/7"

    seq = [(m, p.removeprefix(REPO_PREFIX)) for m, p, _ in gitea.requests]
    assert seq == [
        ("GET", "/pulls"),
        ("GET", "/contents/stub-odeme/kustomization.yaml"),
        ("POST", "/branches"),
        ("PUT", "/contents/stub-odeme/kustomization.yaml"),
        ("GET", "/labels"),
        ("POST", "/labels"),
        ("POST", "/labels"),
        ("POST", "/pulls"),
    ]

    # Writes never touch main and never merge.
    for method, path, body in gitea.writes():
        assert "merge" not in path
        if path.endswith("/branches"):
            assert body["new_branch_name"].startswith("ai/")
        elif path.endswith("/pulls"):
            assert body["head"].startswith("ai/")
            assert body["base"] == "main"
        elif "/contents/" in path:
            assert body["branch"].startswith("ai/")
    assert gitea.branches["main"]["stub-odeme/kustomization.yaml"] == KUSTOMIZATION
    branch_file = gitea.branches["ai/fix-3f6b1d8e-image-revert"][
        "stub-odeme/kustomization.yaml"
    ]
    assert "newTag: 1.4.1   # son surum" in branch_file

    pr = gitea.prs[0]
    assert (
        pr["title"] == "[KentOps AI] odeme-api: image 1.4.2 -> 1.4.1 geri al (INC-0042)"
    )
    assert sorted(pr["labels"]) == sorted([100, 101])
    assert set(gitea.labels) == {"kentops-ai", "team/odeme"}
    commit_msg = next(b["message"] for m, p, b in gitea.requests if m == "PUT")
    assert "INC-0042" in commit_msg


def test_open_fix_pr_config_change_uses_configmap() -> None:
    gitea = FakeGitea(_default_files())
    result = _client(gitea).open_fix_pr(
        _root_cause(affected_services=["otopark-api"]), CONFIG_CHANGE, 57
    )
    assert result.branch == "ai/fix-3f6b1d8e-config-db-pool-max"
    branch_file = gitea.branches[result.branch]["otopark/configmap.yaml"]
    assert 'DB_POOL_MAX: "50"' in branch_file


def test_second_call_is_idempotent() -> None:
    gitea = FakeGitea(_default_files())
    client = _client(gitea)
    first = client.open_fix_pr(_root_cause(), IMAGE_CHANGE, 42)
    writes_after_first = len(gitea.writes())
    second = client.open_fix_pr(_root_cause(), IMAGE_CHANGE, 42)
    assert second.created is False
    assert second.number == first.number
    assert second.branch == first.branch
    assert len(gitea.writes()) == writes_after_first
    assert len(gitea.prs) == 1


def test_existing_branch_is_reused_without_failing() -> None:
    files = _default_files()
    gitea = FakeGitea(files)
    gitea.branches["ai/fix-3f6b1d8e-image-revert"] = dict(files)
    result = _client(gitea).open_fix_pr(_root_cause(), IMAGE_CHANGE, 42)
    assert result.created is True
    assert (
        "newTag: 1.4.1"
        in gitea.branches["ai/fix-3f6b1d8e-image-revert"][
            "stub-odeme/kustomization.yaml"
        ]
    )


def test_guard_blocked_path_makes_no_http_calls() -> None:
    gitea = FakeGitea(_default_files())
    change = IMAGE_CHANGE.model_copy(
        update={"target_path": "stub-odeme/deployment.yaml"}
    )
    with pytest.raises(GuardBlocked):
        _client(gitea).open_fix_pr(_root_cause(), change, 42)
    assert gitea.requests == []


def test_path_traversal_is_blocked() -> None:
    gitea = FakeGitea(_default_files())
    change = IMAGE_CHANGE.model_copy(update={"target_path": "../kustomization.yaml"})
    with pytest.raises(GuardBlocked):
        _client(gitea).open_fix_pr(_root_cause(), change, 42)
    assert gitea.requests == []


def test_token_never_leaks_into_outputs(caplog: pytest.LogCaptureFixture) -> None:
    caplog.set_level(logging.DEBUG)
    gitea = FakeGitea(_default_files())
    client = _client(gitea)
    result = client.open_fix_pr(_root_cause(), IMAGE_CHANGE, 42)
    dumped = json.dumps([body for _, _, body in gitea.requests], default=str)
    assert TOKEN not in dumped
    assert TOKEN not in result.model_dump_json()
    assert TOKEN not in repr(client)
    assert TOKEN not in caplog.text


def test_retries_transient_502_on_contents_read() -> None:
    gitea = FakeGitea(_default_files())
    state = {"failed": False}

    def handler(request: httpx.Request) -> httpx.Response:
        if (
            request.method == "GET"
            and "/contents/" in request.url.path
            and not state["failed"]
        ):
            state["failed"] = True
            return httpx.Response(502)
        return gitea.handle(request)

    sleeps: list[float] = []
    result = _client(gitea, sleeps=sleeps, handler=handler).open_fix_pr(
        _root_cause(), IMAGE_CHANGE, 42
    )
    assert result.created is True
    assert sleeps == [0.5]


def test_from_env_requires_token(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("GITEA_BOT_TOKEN", raising=False)
    with pytest.raises(RuntimeError):
        GiteaFixPrClient.from_env()


def test_from_env_reads_url_and_token(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("GITEA_BOT_TOKEN", TOKEN)
    monkeypatch.setenv("GITEA_URL", "http://gitea.test:3000/")
    client = GiteaFixPrClient.from_env()
    assert "gitea.test:3000" in repr(client)
    assert TOKEN not in repr(client)


# ---------------------------------------------------------------------------
# register_with_bff
# ---------------------------------------------------------------------------


def _fix_result() -> FixPrResult:
    return FixPrResult(
        repo="ibb/city-manifests",
        number=7,
        url="http://gitea.test/ibb/city-manifests/pulls/7",
        branch="ai/fix-3f6b1d8e-image-revert",
        title="[KentOps AI] odeme-api: image 1.4.2 -> 1.4.1 geri al (INC-0042)",
        service="odeme-api",
        change_summary="image tag 1.4.2 -> 1.4.1",
        kind="image_revert",
        created=True,
    )


def test_register_with_bff_posts_create_fix_pr() -> None:
    seen: dict[str, Any] = {}

    def handler(request: httpx.Request) -> httpx.Response:
        seen["url"] = str(request.url)
        seen["headers"] = dict(request.headers)
        seen["body"] = json.loads(request.content)
        return httpx.Response(201, json={"id": "x"})

    out = register_with_bff(
        "http://bff.test/",
        "suggestion",
        "internal-secret",
        INCIDENT_ID,
        _fix_result(),
        http=httpx.Client(transport=httpx.MockTransport(handler)),
    )
    assert out == {"id": "x"}
    assert seen["url"] == f"http://bff.test/internal/incidents/{INCIDENT_ID}/fix-prs"
    assert seen["headers"]["x-kentops-agent"] == "suggestion"
    assert seen["headers"]["x-kentops-internal-token"] == "internal-secret"
    assert seen["body"]["changeSummary"] == "image tag 1.4.2 -> 1.4.1"
    assert seen["body"]["kind"] == "image_revert"
    assert seen["body"]["number"] == 7


def test_register_with_bff_404_is_tolerated() -> None:
    http = httpx.Client(transport=httpx.MockTransport(lambda r: httpx.Response(404)))
    assert (
        register_with_bff(
            "http://bff.test", "suggestion", None, INCIDENT_ID, _fix_result(), http=http
        )
        is None
    )


def test_register_with_bff_connection_failure_is_tolerated() -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError("refused", request=request)

    http = httpx.Client(transport=httpx.MockTransport(handler))
    out = register_with_bff(
        "http://bff.test",
        "suggestion",
        None,
        INCIDENT_ID,
        _fix_result(),
        http=http,
        sleep=lambda _: None,
    )
    assert out is None
