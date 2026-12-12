#!/usr/bin/env python3
"""Contract checks that go beyond `.github/scripts/validate_contracts.py`.

Run from the repo root: ``python contracts/tools/validate.py`` (CI job ``contracts`` runs it too).
Needs ``jsonschema>=4.18`` and ``pyyaml``.

Checks
------
1. OpenAPI files (``contracts/*.openapi.yaml``)
   - ``openapi`` is 3.1.x.
   - every ``$ref`` resolves (local ``#/...`` and external ``skill-card.schema.json#/...``).
   - every component schema of type object (or ``allOf``) has at least one entry in ``examples``,
     and every example validates against its schema (``$ref`` resolved).
   - every path item has ``x-status: implemented|planned`` (the BFF contract test reads it).
2. ``contracts/topology.yaml`` validates against ``contracts/schemas/topology.schema.json``,
   every ``dependsOn`` points at a known service and there are no duplicate names.
3. ``docs/knowledge/runbooks/*.md`` have the front-matter keys from the runbook README.
"""

from __future__ import annotations

import copy
import json
import re
import sys
from pathlib import Path
from typing import Any

try:
    import jsonschema
    import yaml
except ImportError as exc:  # pragma: no cover
    print(f"ERROR: missing package {exc.name}: python -m pip install jsonschema pyyaml", file=sys.stderr)
    sys.exit(2)

ROOT = Path(__file__).resolve().parents[2]
CONTRACTS = ROOT / "contracts"
errors: list[str] = []
validated_examples = 0


def err(msg: str) -> None:
    errors.append(msg)


def rel(p: Path) -> str:
    return p.relative_to(ROOT).as_posix()


def inline_external_refs(node: Any, base: Path, file_cache: dict[str, Any]) -> Any:
    """Replace ``$ref: file.json[#/pointer]`` by the referenced content (so one self-contained document remains)."""
    if isinstance(node, dict):
        ref = node.get("$ref")
        if isinstance(ref, str) and not ref.startswith("#"):
            file_part, _, pointer = ref.partition("#")
            target_path = (base / file_part).resolve()
            if file_part not in file_cache:
                file_cache[file_part] = json.loads(target_path.read_text(encoding="utf-8"))
            whole = copy.deepcopy(file_cache[file_part])
            target = whole
            if pointer:
                for part in pointer.lstrip("/").split("/"):
                    target = target[part.replace("~1", "/").replace("~0", "~")]
            target = resolve_local(target, whole)
            if isinstance(target, dict):
                for key in ("$id", "$schema", "$defs"):
                    target.pop(key, None)
            rest = {k: v for k, v in node.items() if k != "$ref"}
            merged = {**target, **rest} if isinstance(target, dict) else target
            return inline_external_refs(merged, base, file_cache)
        return {k: inline_external_refs(v, base, file_cache) for k, v in node.items()}
    if isinstance(node, list):
        return [inline_external_refs(v, base, file_cache) for v in node]
    return node


def resolve_local(node: Any, root: Any) -> Any:
    """Inline `#/...` refs of an external file against that file's own root."""
    if isinstance(node, dict):
        ref = node.get("$ref")
        if isinstance(ref, str) and ref.startswith("#/"):
            cur = root
            for part in ref[2:].split("/"):
                cur = cur[part]
            return resolve_local(copy.deepcopy(cur), root)
        return {k: resolve_local(v, root) for k, v in node.items() if k != "$defs"}
    if isinstance(node, list):
        return [resolve_local(v, root) for v in node]
    return node


def collect_refs(node: Any, out: list[str]) -> None:
    if isinstance(node, dict):
        for k, v in node.items():
            if k == "$ref" and isinstance(v, str):
                out.append(v)
            else:
                collect_refs(v, out)
    elif isinstance(node, list):
        for v in node:
            collect_refs(v, out)


def resolve_pointer(doc: Any, ref: str) -> bool:
    cur = doc
    for part in ref.lstrip("#/").split("/"):
        part = part.replace("~1", "/").replace("~0", "~")
        if isinstance(cur, dict) and part in cur:
            cur = cur[part]
        else:
            return False
    return True


def check_openapi(path: Path) -> None:
    doc = yaml.safe_load(path.read_text(encoding="utf-8"))
    name = rel(path)
    if not str(doc.get("openapi", "")).startswith("3.1"):
        err(f"{name}: openapi must be 3.1.x, found {doc.get('openapi')!r}")
    doc = inline_external_refs(doc, path.parent, {})
    refs: list[str] = []
    collect_refs(doc, refs)
    for ref in refs:
        if not ref.startswith("#") or not resolve_pointer(doc, ref):
            err(f"{name}: unresolved $ref {ref}")
    for p, item in (doc.get("paths") or {}).items():
        if item.get("x-status") not in ("implemented", "planned"):
            err(f"{name}: path {p} needs x-status: implemented|planned")
    schemas = (doc.get("components") or {}).get("schemas") or {}
    components = {"components": doc.get("components", {})}
    for sname, schema in schemas.items():
        needs_example = schema.get("type") == "object" or "allOf" in schema or (
            isinstance(schema.get("type"), list) and "object" in schema["type"]
        )
        examples = schema.get("examples")
        if needs_example and not examples:
            err(f"{name}: components.schemas.{sname} has no `examples`")
            continue
        for i, example in enumerate(examples or []):
            global validated_examples
            validated_examples += 1
            validator = jsonschema.Draft202012Validator(
                {**components, "$ref": f"#/components/schemas/{sname}"},
                format_checker=jsonschema.FormatChecker(),
            )
            for violation in validator.iter_errors(example):
                loc = "/".join(str(x) for x in violation.absolute_path) or "<root>"
                err(f"{name}: {sname} example #{i} invalid at {loc}: {violation.message[:200]}")


def check_topology() -> None:
    path = CONTRACTS / "topology.yaml"
    schema_path = CONTRACTS / "schemas" / "topology.schema.json"
    doc = yaml.safe_load(path.read_text(encoding="utf-8"))
    schema = json.loads(schema_path.read_text(encoding="utf-8"))
    for violation in jsonschema.Draft202012Validator(schema).iter_errors(doc):
        loc = "/".join(str(x) for x in violation.absolute_path)
        err(f"{rel(path)}: invalid at {loc}: {violation.message[:200]}")
    names = [s.get("name") for s in doc.get("services", [])]
    if len(names) != len(set(names)):
        err(f"{rel(path)}: duplicate service names")
    known = set(names)
    for s in doc.get("services", []):
        for dep in s.get("dependsOn", []):
            if dep not in known:
                err(f"{rel(path)}: {s['name']} dependsOn unknown service {dep}")
    teams = {t["id"] for t in doc.get("teams", [])}
    for s in doc.get("services", []):
        if s.get("team") not in teams:
            err(f"{rel(path)}: {s['name']} has team {s.get('team')!r} that is not listed under `teams`")


FRONT = re.compile(r"\A---\n(.*?)\n---\n", re.S)
RUNBOOK_KEYS = {"id", "title", "team", "serviceType", "alertnames", "tags"}


def check_runbooks() -> None:
    folder = ROOT / "docs" / "knowledge" / "runbooks"
    for md in sorted(folder.glob("*.md")):
        if md.name.lower() == "readme.md":
            continue
        text = md.read_text(encoding="utf-8").replace("\r\n", "\n")
        m = FRONT.match(text)
        if not m:
            err(f"{rel(md)}: missing YAML front-matter")
            continue
        meta = yaml.safe_load(m.group(1)) or {}
        if set(meta) != RUNBOOK_KEYS:
            err(f"{rel(md)}: front-matter keys must be exactly {sorted(RUNBOOK_KEYS)}, found {sorted(meta)}")
        if meta.get("id") != md.stem:
            err(f"{rel(md)}: id must equal the file name")
        if meta.get("serviceType") not in ("web", "api", "db", "worker", "gateway"):
            err(f"{rel(md)}: bad serviceType {meta.get('serviceType')!r}")


def main() -> int:
    for oa in sorted(CONTRACTS.glob("*.openapi.yaml")):
        check_openapi(oa)
    check_topology()
    check_runbooks()
    if errors:
        print(f"FAILED: {len(errors)} problem(s)", file=sys.stderr)
        for e in errors:
            print(f"  ERROR: {e}", file=sys.stderr)
        return 1
    print(f"OK: {validated_examples} OpenAPI schema examples, topology and runbooks are valid.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
