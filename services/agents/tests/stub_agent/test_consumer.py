"""Consumer loop: acknowledge only after successful processing; group creation tolerates BUSYGROUP."""

from __future__ import annotations

import redis
from stub_agent.consumer import ALERTS_STREAM, GROUP, ensure_group, run_once


class FakeRedis:
    def __init__(self, entries: list[tuple[str, dict[str, str]]]) -> None:
        self.entries = entries
        self.acked: list[str] = []
        self.group_error: Exception | None = None

    def xautoclaim(self, *args: object, **kwargs: object) -> tuple[str, list, list]:
        return ("0-0", [], [])

    def xreadgroup(self, group: str, consumer: str, streams: dict, count: int, block: int) -> list:
        assert group == GROUP and streams == {ALERTS_STREAM: ">"}
        if not self.entries:
            return []
        batch, self.entries = self.entries, []
        return [(ALERTS_STREAM, batch)]

    def xack(self, stream: str, group: str, msg_id: str) -> int:
        assert stream == ALERTS_STREAM and group == GROUP
        self.acked.append(msg_id)
        return 1

    def xgroup_create(self, *args: object, **kwargs: object) -> bool:
        if self.group_error is not None:
            raise self.group_error
        return True


def test_message_is_acked_only_after_successful_processing() -> None:
    seen: list[str | None] = []

    def handler(data: str | None) -> None:
        seen.append(data)
        if data == "bad":
            raise RuntimeError("boom")

    client = FakeRedis([("1-0", {"data": "good"}), ("2-0", {"data": "bad"})])
    processed = run_once(client, handler, "agent-pod-1")

    assert processed == 1
    assert client.acked == ["1-0"]  # 2-0 stays pending for XAUTOCLAIM
    assert seen == ["good", "bad"]


def test_ensure_group_ignores_busygroup() -> None:
    client = FakeRedis([])
    client.group_error = redis.ResponseError("BUSYGROUP Consumer Group name already exists")
    ensure_group(client)  # must not raise


def test_ensure_group_raises_on_other_errors() -> None:
    client = FakeRedis([])
    client.group_error = redis.ResponseError("WRONGTYPE something else")
    try:
        ensure_group(client)
    except redis.ResponseError:
        return
    raise AssertionError("expected ResponseError")
