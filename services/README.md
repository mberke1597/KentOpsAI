# services/

**Sahip:** Berke (bff, model-gateway), Mirac (agents)

**Amaç:** Platformun backend servislerinin kaynak kodu. Her servis kendi alt dizininde yaşar.

- `bff/`: ASP.NET Core BFF (Berke).
- `model-gateway/`: Ollama'nın tek istemcisi olan ASP.NET Core API (Berke).
- `agents/`: Python ajanları (Mirac).
