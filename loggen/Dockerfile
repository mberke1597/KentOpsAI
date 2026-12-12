# loggen: KentOps sentetik log üreticileri (yalnızca Python standart kütüphanesi, ek bağımlılık yok).
# Build context: loggen/   (docker build -t kentops/loggen:dev loggen)
# Çalıştırma: python generate_<app>.py --follow  (bkz. infra/platform/loggen/deployment.yaml)
FROM python:3.12.12-slim-bookworm

ENV PYTHONUNBUFFERED=1 \
    PYTHONDONTWRITEBYTECODE=1 \
    OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318

RUN groupadd --system --gid 10001 loggen \
 && useradd --system --uid 10001 --gid loggen --no-create-home --shell /usr/sbin/nologin loggen

WORKDIR /app
COPY common.py follow.py metrics.py runtime.py generate_ispark.py generate_istanbulkart.py generate_metro.py generate_traffic.py ./
COPY data/ ./data/

USER 10001:10001
EXPOSE 8081 8082 8083 8084
# Varsayılan: İSPARK, follow modunda. Diğer üreteçler için komut geçersiz kılınır.
ENTRYPOINT ["python", "-u"]
CMD ["generate_ispark.py", "--follow"]
