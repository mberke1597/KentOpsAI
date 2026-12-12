# Stub agent image. Build context is services/agents:
#   docker build -f services/agents/stub_agent/Dockerfile -t kentops/stub-agent:dev services/agents
FROM python:3.12-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1

WORKDIR /app

# Only what the package needs; tests and data/ fixtures stay out of the image.
COPY pyproject.toml ./
COPY kentops_agents ./kentops_agents
COPY stub_agent ./stub_agent
RUN pip install ".[stub]" && rm -rf /app/kentops_agents /app/stub_agent /app/pyproject.toml

RUN groupadd --system --gid 10001 app && useradd --system --uid 10001 --gid app --no-create-home app
USER 10001:10001

CMD ["python", "-m", "stub_agent"]
