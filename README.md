# KentOps AI

**Belediyenin dijital hizmetleri için yerel yapay zekâ destekli operasyon merkezi (AIOps).**

"Şehrin Geleceğini Kodla: Yapay Zekâ Hackathonu" için geliştirildi (Kategori 8: AIOps ve Ağ Güvenliği).

KentOps, İBB benzeri dijital hizmetlerin (İSPARK, İstanbulkart, Metro İstanbul, Trafik, Ödeme, Çevre) loglarını ve metriklerini izler. Bir sorun çıktığında yüzlerce alarmı tek bir olayda birleştirir, kök nedeni Türkçe açıklar ve düzeltmeyi **bir insanın onaylayacağı bir pull request** olarak önerir. Yapay zekâ tamamen **yerelde** çalışır: hiçbir log veya veri belediye dışına çıkmaz.

---

## Ne yapar?

1. **İzler:** Uygulamalar OpenTelemetry ile log, metrik ve iz gönderir. Prometheus ve Loki bunları toplar.
2. **Birleştirir:** Alertmanager alarmları BFF'e iletir; ajan, aynı kök nedene ait alarmları tek olayda toplar.
3. **Açıklar:** Ajan ilgili logları ve metrikleri çeker, kişisel verileri maskeler, yerel modelden (Ollama, `qwen2.5`) Türkçe kök neden özeti ve güven skoru ister.
4. **Önerir:** Düzeltme, Gitea'da bir pull request olarak açılır. Yapay zekânın birleştirme yetkisi yoktur.
5. **Uygular:** Bir kişi PR'ı birleştirir, Argo CD değişikliği kümeye uygular (GitOps).
6. **Öğrenir:** Çözülen olaylar onaylı "bilgi kartlarına" dönüşür; başka ekipler benzer sorunlarda bu kartları (RAG ile) yeniden kullanır.

Yöneticiler sonucu **yönetici panelinde** (http://kentops.localhost), operatörler ayrıntıyı **Grafana**'da (http://grafana.localhost) görür.

## Mimari

```
 demo-city                observability             kentops                  kentops-ai
┌──────────────┐  OTLP   ┌────────────────┐ webhook ┌───────────────┐ Redis  ┌──────────────────┐
│ stub-odeme   │────────►│ OTel Collector │         │ BFF (.NET)    │◄──────►│ Ajanlar (Python) │
│ loggen       │         │ Prometheus     │────────►│ /bff  /internal│ streams│ orkestratör      │
│ (İSPARK,     │         │ Alertmanager   │         │ SignalR        │        │ izleme/öneri/    │
│  İstanbulkart│         │ Loki, Grafana  │◄────────┤ PostgreSQL     │        │ postmortem       │
│  Metro, TKM, │         └────────────────┘ sorgu   │ + pgvector     │        └────────┬─────────┘
│  Çevre)      │                                    └──────┬────────┘                 │
└──────▲───────┘                                           │                 ┌────────▼─────────┐
       │ Argo CD sync          gitops                      │ /bff            │ model-gateway    │
       │                ┌──────────────────┐               ▼                 │ (PII maskeleme,  │
       └────────────────┤ Gitea + Argo CD  │◄── AI fix PR  Web (React)       │  token metrikleri)│
                        └──────────────────┘   insan onayı yönetici paneli   └────────┬─────────┘
                                                                                      ▼
                                                                             Ollama (GPU, yerel)
```

Tamamı tek bir Docker Desktop Kubernetes kümesinde çalışır. Ayrıntılar: [`plan.md`](plan.md), [`docs/adr/`](docs/adr/), [`contracts/`](contracts/).

## Teknoloji

| Katman | Teknoloji |
|---|---|
| Platform | Docker Desktop Kubernetes (Windows + WSL2), Helm, Kustomize |
| Yerel yapay zekâ | Ollama (NVIDIA GPU), `qwen2.5` + `nomic-embed-text` / `bge-m3` |
| Gözlemlenebilirlik | OpenTelemetry Collector, Prometheus, Alertmanager, Loki, Grafana |
| Backend | .NET 10 (BFF, model-gateway), PostgreSQL + pgvector, Redis Streams, SignalR |
| Ajanlar | Python 3.12 (orkestratör + alt ajanlar, beceriler, RAG) |
| Web | React + TypeScript + Vite, Astryx tasarım sistemi, MapLibre (çevrimdışı İstanbul haritası) |
| GitOps | Gitea, Argo CD |
| Veri | Gerçek İBB açık verisiyle beslenen sentetik log üreticileri (`loggen/`) |

## Depo düzeni

| Klasör | İçerik |
|---|---|
| [`contracts/`](contracts/) | Tüm bileşenler arası sözleşmeler (OpenAPI, JSON Schema, akışlar, topoloji). Değişiklik ayrı PR ile yapılır. |
| [`services/bff/`](services/bff/) | Backend for Frontend: `/bff` (web), `/internal` (ajanlar, webhook'lar), veritabanı |
| [`services/model-gateway/`](services/model-gateway/) | Ollama'ya giden tek kapı: maskeleme, sınırlar, metrikler |
| [`services/agents/`](services/agents/) | Python ajanları ve beceriler |
| [`apps/`](apps/) | Demo uygulamaları (`stub-odeme`) ve kaos senaryoları |
| [`loggen/`](loggen/) | İSPARK, İstanbulkart, Metro, Trafik, Çevre için gerçek zamanlı log üreticileri |
| [`web/`](web/) | Yönetici paneli (React) |
| [`infra/`](infra/) | Küme kurulumu: betikler, manifest'ler, gözlemlenebilirlik, GPU, GitOps |
| [`docs/`](docs/) | Karar kayıtları (ADR), araştırmalar, planlar, demo dokümanları |

## Hızlı başlangıç (geliştirici dizüstü, profil `dev`)

Gerekenler: Windows 11 + WSL2, NVIDIA sürücüsü, Docker Desktop (Kubernetes açık), Git, Helm 3.12+.

```powershell
git clone https://github.com/mberke1597/KentOpsAI.git
cd KentOpsAI
kubectl config use-context docker-desktop

.\infra\scripts\doctor.ps1                     # ön koşul kontrolü
.\web\scripts\fetch-map.ps1                    # çevrimdışı İstanbul haritası (~36 MB)
.\infra\scripts\bootstrap.ps1                  # tüm adımlar (profil dev)
.\infra\scripts\pull-models.ps1 -Profile dev   # qwen2.5:3b + nomic-embed-text
.\infra\scripts\bootstrap.ps1 -Only platform   # bilgi tabanını modellerle indeksler
.\infra\scripts\e2e-smoke.ps1                  # uçtan uca test
```

Demo bilgisayarında (RTX 4070) kurulum için: **[`docs/DEMO-KURULUM.md`](docs/DEMO-KURULUM.md)**.

### Adresler

| Adres | Ne |
|---|---|
| http://kentops.localhost | Yönetici paneli |
| http://grafana.localhost | Grafana (kullanıcı `admin`) |
| http://gitea.localhost | Gitea (yapay zekâ düzeltme PR'ları) |
| http://argocd.localhost | Argo CD |
| http://odeme.localhost | Demo ödeme uygulaması |

Parolalar kurulumda kümede üretilir, Git'te yoktur. Örnek: `kubectl --context docker-desktop -n observability get secret grafana-admin -o jsonpath="{.data.admin-password}"` çıktısını base64'ten çözün.

### Sadece web paneli (backend olmadan)

```powershell
cd web
npm ci
npm run dev    # örnek verilerle (MSW) çalışır
```

## Geliştirme kuralları

- `master`'a doğrudan push yok; her iş `feat/*` dalında, PR ile. CI (`ci-ok`) yeşil olmadan birleştirme yok.
- Sözleşme (`contracts/`) değişikliği ayrı PR ile ve ilgili tüm sahiplerin onayıyla.
- Sırlar Git'e girmez; kümede üretilir.
- Yapay zekâ bileşenleri internete çıkmaz; dış LLM API'si kullanılmaz.
- Ayrıntılar: [`AGENTS.md`](AGENTS.md), [`CLAUDE.md`](CLAUDE.md), [`plan.md`](plan.md) §9-§10.

## Ekip

| Kişi | Alan |
|---|---|
| Berke | Backend (.NET), Kubernetes/altyapı, web paneli |
| Menesay | Uygulamalar, sentetik loglar (`loggen/`), OpenTelemetry |
| Mirac | Python ajanları |

Ekip içi iş dağılımı ve teslim kriterleri: [`docs/handoff.md`](docs/handoff.md).
