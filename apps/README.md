# apps/

**Sahip:** Menesay

**Amaç:** Simüle edilen İBB uygulamalarının kaynak kodu (frontend, backend, Dockerfile). Her uygulama kendi alt dizininde yaşar.

- `stub-odeme/`: Claude'un yazdığı geçici stub uygulama; Menesay sonra değiştirir veya siler.
- `synthetic-logs/`: Simüle servisler için OTLP log ve metric üretici.
- `chaos/`: Senaryo üretici ve replay.
