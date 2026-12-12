# Stub agent tests

Owner: Claude (stub agent). Run from `services/agents`: `py -3.12 -m pytest tests/stub_agent`.

No network and no real Redis: BFF, Loki and Prometheus are `httpx.MockTransport`; the model gateway is a fake
`LLMProvider`; the consumer is tested with a fake Redis client. `stub_harness.py` holds the shared doubles.
