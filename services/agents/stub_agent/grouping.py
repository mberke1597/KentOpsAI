"""Same-service time-window grouping: the first firing alert opens an incident, later ones within the window attach."""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass, field


@dataclass
class Group:
    service: str
    incident_id: str
    opened_at: float
    first_alert: dict[str, str]  # alertname, summary, severity, team (plain strings, no PII handling needed here)
    alert_ids: set[str] = field(default_factory=set)
    investigated: bool = False


class IncidentGrouper:
    """Keeps at most one open group per service. A group is open for `window_seconds` after it was opened."""

    def __init__(self, window_seconds: int, clock: Callable[[], float]) -> None:
        self._window = float(window_seconds)
        self._clock = clock
        self._groups: dict[str, Group] = {}

    def open_group(self, service: str) -> Group | None:
        group = self._groups.get(service)
        if group is None:
            return None
        if self._clock() - group.opened_at >= self._window:
            del self._groups[service]
            return None
        return group

    def open(self, service: str, incident_id: str, first_alert: dict[str, str], alert_id: str) -> Group:
        group = Group(
            service=service,
            incident_id=incident_id,
            opened_at=self._clock(),
            first_alert=first_alert,
            alert_ids={alert_id},
        )
        self._groups[service] = group
        return group
