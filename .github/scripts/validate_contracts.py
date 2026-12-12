#!/usr/bin/env python3
"""Validate the shared contracts under ``contracts/``.

Run from CI (job ``contracts`` in ``.github/workflows/ci.yml``) or locally:
``python .github/scripts/validate_contracts.py``

Conventions
-----------
Schemas
    Every ``contracts/**/*.json`` file that is named ``*.schema.json`` or lives
    under ``contracts/schemas/`` is a JSON Schema and must be valid for the
    Draft 2020-12 meta-schema. Files inside ``contracts/examples/`` are not
    schemas, even if their name ends with ``.schema.json``.

Examples
    Example payloads live in ``contracts/examples/<name>/*.json``, where
    ``<name>`` is the schema basename without the ``.schema.json`` suffix (or
    without ``.json`` for files in ``contracts/schemas/``). For example, the
    schema ``contracts/schemas/streams-envelope.json`` is checked against the
    payloads in ``contracts/examples/streams-envelope/``, and the schema
    ``contracts/skill-card.schema.json`` against ``contracts/examples/skill-card/``.
    The schema is looked up as ``contracts/schemas/<name>.json`` first, then as
    ``contracts/<name>.schema.json``. An examples directory without a matching
    schema is an error. Only the direct ``*.json`` children of each examples
    directory are validated.

YAML
    Every ``contracts/**/*.yaml`` and ``*.yml`` file must parse with
    ``yaml.safe_load``.

If ``contracts/`` contains no JSON or YAML files, the script prints a notice and
exits 0.

Exit codes: 0 = all checks passed (or nothing to check), 1 = validation errors,
2 = required Python packages (``jsonschema``, ``pyyaml``) are not installed.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path
from typing import Any

# This file lives at <repo>/.github/scripts/validate_contracts.py.
REPO_ROOT = Path(__file__).resolve().parents[2]
CONTRACTS_DIR = REPO_ROOT / "contracts"
SCHEMAS_DIR = CONTRACTS_DIR / "schemas"
EXAMPLES_DIR = CONTRACTS_DIR / "examples"

SCHEMA_SUFFIX = ".schema.json"
DATA_SUFFIXES = (".json", ".yaml", ".yml")
YAML_SUFFIXES = (".yaml", ".yml")

EXIT_OK = 0
EXIT_FAILURES = 1
EXIT_MISSING_DEPENDENCIES = 2


def rel(path: Path) -> str:
    """Return a repo-relative POSIX path for readable messages."""
    return path.relative_to(REPO_ROOT).as_posix()


def format_json_path(parts: Any) -> str:
    """Render a JSON path (a deque of keys/indexes) such as ``/items/0/id``."""
    items = list(parts)
    if not items:
        return "<root>"
    return "/" + "/".join(str(item) for item in items)


def list_contract_files() -> list[Path]:
    """Return every regular file under ``contracts/``, sorted for stable output."""
    if not CONTRACTS_DIR.is_dir():
        return []
    return sorted(path for path in CONTRACTS_DIR.rglob("*") if path.is_file())


def is_schema_file(path: Path) -> bool:
    """Return True if a JSON file is a schema under the naming convention."""
    if path.suffix != ".json":
        return False
    if EXAMPLES_DIR in path.parents:
        return False
    return path.name.endswith(SCHEMA_SUFFIX) or SCHEMAS_DIR in path.parents


def find_schema_for(name: str) -> Path | None:
    """Locate the schema for an example directory named ``name``."""
    candidates = [
        SCHEMAS_DIR / f"{name}.json",
        CONTRACTS_DIR / f"{name}{SCHEMA_SUFFIX}",
    ]
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    return None


def load_json(path: Path) -> Any:
    """Load a JSON file, raising ValueError with a readable message on failure."""
    try:
        with path.open(encoding="utf-8") as handle:
            return json.load(handle)
    except json.JSONDecodeError as exc:
        raise ValueError(
            f"invalid JSON at line {exc.lineno}, column {exc.colno}: {exc.msg}"
        ) from exc
    except (OSError, UnicodeDecodeError) as exc:
        raise ValueError(f"cannot read file: {exc}") from exc


def check_yaml_files(yaml: Any, errors: list[str]) -> int:
    """Check (c): every YAML file under contracts/ parses. Returns files checked."""
    checked = 0
    for path in list_contract_files():
        if path.suffix not in YAML_SUFFIXES:
            continue
        checked += 1
        try:
            with path.open(encoding="utf-8") as handle:
                yaml.safe_load(handle)
        except yaml.YAMLError as exc:
            errors.append(f"{rel(path)}: YAML parse error: {exc}")
        except (OSError, UnicodeDecodeError) as exc:
            errors.append(f"{rel(path)}: cannot read file: {exc}")
    return checked


def check_schema_files(jsonschema: Any, errors: list[str]) -> int:
    """Check (a): every schema file is a valid Draft 2020-12 JSON Schema."""
    checked = 0
    for path in list_contract_files():
        if not is_schema_file(path):
            continue
        checked += 1
        try:
            schema = load_json(path)
        except ValueError as exc:
            errors.append(f"{rel(path)}: {exc}")
            continue
        try:
            jsonschema.Draft202012Validator.check_schema(schema)
        except jsonschema.exceptions.SchemaError as exc:
            location = format_json_path(exc.path)
            errors.append(
                f"{rel(path)}: not a valid JSON Schema (Draft 2020-12) "
                f"at {location}: {exc.message}"
            )
    return checked


def check_examples(jsonschema: Any, errors: list[str]) -> int:
    """Check (b): example payloads validate against their schema. Returns payloads checked."""
    if not EXAMPLES_DIR.is_dir():
        return 0

    checked = 0
    for name_dir in sorted(path for path in EXAMPLES_DIR.iterdir() if path.is_dir()):
        example_files = sorted(name_dir.glob("*.json"))
        if not example_files:
            continue

        schema_path = find_schema_for(name_dir.name)
        if schema_path is None:
            errors.append(
                f"{rel(name_dir)}/: no schema for these examples; expected "
                f"contracts/schemas/{name_dir.name}.json or "
                f"contracts/{name_dir.name}{SCHEMA_SUFFIX}"
            )
            continue

        try:
            schema = load_json(schema_path)
            jsonschema.Draft202012Validator.check_schema(schema)
            validator = jsonschema.Draft202012Validator(schema)
        except ValueError as exc:
            errors.append(f"{rel(schema_path)}: cannot load schema: {exc}")
            continue
        except jsonschema.exceptions.SchemaError as exc:
            # Already reported by check_schema_files; do not repeat it here.
            errors.append(
                f"{rel(example_files[0])}: cannot validate examples, schema "
                f"{rel(schema_path)} is invalid (see its error above)"
            )
            continue

        for example in example_files:
            checked += 1
            try:
                payload = load_json(example)
            except ValueError as exc:
                errors.append(f"{rel(example)}: {exc}")
                continue
            for violation in validator.iter_errors(payload):
                errors.append(
                    f"{rel(example)}: does not match {rel(schema_path)} "
                    f"at {format_json_path(violation.absolute_path)}: "
                    f"{violation.message}"
                )
    return checked


def main() -> int:
    files = list_contract_files()
    has_checkable_files = any(path.suffix in DATA_SUFFIXES for path in files)
    if not has_checkable_files:
        print("NOTICE: no JSON/YAML files under contracts/ yet; nothing to validate.")
        return EXIT_OK

    # Imported here so that a missing package gives a clear message instead of a traceback.
    try:
        import jsonschema
        import yaml
    except ImportError as exc:
        print(
            f"ERROR: missing Python package ({exc.name}). Install it with: "
            "python -m pip install jsonschema pyyaml",
            file=sys.stderr,
        )
        return EXIT_MISSING_DEPENDENCIES

    errors: list[str] = []
    yaml_count = check_yaml_files(yaml, errors)
    schema_count = check_schema_files(jsonschema, errors)
    example_count = check_examples(jsonschema, errors)

    if errors:
        print(f"FAILED: {len(errors)} contract problem(s) found:", file=sys.stderr)
        for message in errors:
            print(f"  ERROR: {message}", file=sys.stderr)
        return EXIT_FAILURES

    print(
        f"OK: {schema_count} schema file(s), {example_count} example payload(s), "
        f"{yaml_count} YAML file(s) checked."
    )
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())
