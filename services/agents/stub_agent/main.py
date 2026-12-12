"""Process wiring: settings -> clients -> consumer loop. Stops cleanly on SIGTERM / SIGINT."""

from __future__ import annotations

import logging
import signal
import socket
import threading
import time
from types import FrameType

import httpx
import redis
from kentops_agents.gateway.providers import GatewayHttpProvider

from stub_agent.analyzer import RootCauseAnalyzer
from stub_agent.bff import BffClient
from stub_agent.config import Settings
from stub_agent.consumer import run_forever
from stub_agent.evidence import EvidenceCollector
from stub_agent.grouping import IncidentGrouper
from stub_agent.processor import AlertProcessor

log = logging.getLogger("stub_agent")


def build_processor(settings: Settings) -> AlertProcessor:
    http = httpx.Client(timeout=10.0)
    bff = BffClient(http, settings.bff_url, settings.agent_name, settings.internal_token)
    evidence = EvidenceCollector(http, settings.loki_url, settings.prometheus_url)
    provider = GatewayHttpProvider(base_url=settings.gateway_url, timeout_s=60.0)
    analyzer = RootCauseAnalyzer(
        provider,
        agent_name=settings.agent_name,
        max_tokens=settings.max_tokens,
        review_threshold=settings.review_confidence_threshold,
    )
    return AlertProcessor(
        bff=bff,
        grouper=IncidentGrouper(settings.group_window_seconds, clock=time.monotonic),
        evidence=evidence,
        analyzer=analyzer,
        window_seconds=settings.group_window_seconds,
    )


def main() -> int:
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s %(message)s")
    settings = Settings.from_env()
    consumer = socket.gethostname()
    client = redis.Redis(
        host=settings.redis_host,
        port=settings.redis_port,
        password=settings.redis_password,
        decode_responses=True,
        socket_connect_timeout=5,
        socket_timeout=10,
    )
    processor = build_processor(settings)

    stop = threading.Event()

    def _request_stop(signum: int, _frame: FrameType | None) -> None:
        log.info("signal %d received; stopping after the current iteration", signum)
        stop.set()

    signal.signal(signal.SIGTERM, _request_stop)
    signal.signal(signal.SIGINT, _request_stop)

    log.info("stub agent started consumer=%s agent=%s", consumer, settings.agent_name)
    run_forever(client, processor.handle, consumer, stop)
    log.info("stub agent stopped")
    return 0
