"""Redis Streams consumer for alerts.in (consumer group `agents`, see contracts/streams.md)."""

from __future__ import annotations

import logging
import threading
from collections.abc import Callable
from typing import Any

import redis

log = logging.getLogger("stub_agent.consumer")

ALERTS_STREAM = "alerts.in"
GROUP = "agents"
MIN_IDLE_MS = 60_000
READ_BLOCK_MS = 2000
BATCH_SIZE = 10
RECONNECT_DELAY_S = 2.0


def ensure_group(client: Any) -> None:
    try:
        client.xgroup_create(ALERTS_STREAM, GROUP, id="$", mkstream=True)
    except redis.ResponseError as exc:
        if "BUSYGROUP" not in str(exc):
            raise


def _handle_entries(
    client: Any,
    entries: list[tuple[str, dict[str, str]]],
    handler: Callable[[str | None], None],
) -> int:
    done = 0
    for msg_id, fields in entries:
        try:
            handler(fields.get("data"))
        except Exception as exc:
            # Not acknowledged: the message stays pending and XAUTOCLAIM re-delivers it later.
            log.error("processing failed for message %s (%s); left pending", msg_id, type(exc).__name__)
            log.debug("processing failure detail", exc_info=True)
            continue
        client.xack(ALERTS_STREAM, GROUP, msg_id)
        done += 1
    return done


def run_once(client: Any, handler: Callable[[str | None], None], consumer: str) -> int:
    """One loop iteration: reclaim idle pending messages, then read new ones. Returns acknowledged count."""
    acked = 0
    claimed = client.xautoclaim(ALERTS_STREAM, GROUP, consumer, min_idle_time=MIN_IDLE_MS, start_id="0-0", count=BATCH_SIZE)
    acked += _handle_entries(client, list(claimed[1]), handler)

    response = client.xreadgroup(GROUP, consumer, {ALERTS_STREAM: ">"}, count=BATCH_SIZE, block=READ_BLOCK_MS)
    for _stream, entries in response or []:
        acked += _handle_entries(client, list(entries), handler)
    return acked


def run_forever(
    client: Any,
    handler: Callable[[str | None], None],
    consumer: str,
    stop: threading.Event,
) -> None:
    ensure_group(client)
    while not stop.is_set():
        try:
            run_once(client, handler, consumer)
        except redis.RedisError as exc:
            log.warning("redis error (%s); retrying", type(exc).__name__)
            stop.wait(RECONNECT_DELAY_S)
            try:
                ensure_group(client)
            except redis.RedisError:
                continue
