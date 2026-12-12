"""Lazy-loading SkillRegistry for agent SKILL.md definitions."""

from __future__ import annotations

from pathlib import Path


class SkillRegistry:
    def __init__(self, catalog_dir: Path | None = None) -> None:
        if catalog_dir is None:
            catalog_dir = Path(__file__).resolve().parents[2] / "skills_catalog"
        self.catalog_dir = catalog_dir
        self._cache: dict[str, str] = {}

    def list_skills(self) -> list[str]:
        if not self.catalog_dir.exists():
            return []
        return sorted(
            p.name for p in self.catalog_dir.iterdir() if p.is_dir() and (p / "SKILL.md").exists()
        )

    def load_instructions(self, skill_name: str) -> str:
        """Load only the requested skill's SKILL.md (lazy-loaded & cached)."""
        if skill_name in self._cache:
            return self._cache[skill_name]
        skill_file = self.catalog_dir / skill_name / "SKILL.md"
        if not skill_file.exists():
            raise FileNotFoundError(f"Skill definition not found: {skill_file}")
        content = skill_file.read_text(encoding="utf-8")
        self._cache[skill_name] = content
        return content
