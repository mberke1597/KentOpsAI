# KentOps AI – Mimari Spesifikasyonu

> **Bu sayfa ADR-0002/0003 ile kısmen geçersizdir, güncel tasarım: plan.md (tam güncelleme Phase 8'de).**

> Kaynak: paylaşılan sohbet (claude.ai/share/076b7146-890c-467d-b6d0-0015f0ae01b2).
> "(öneri)" ile işaretli maddeler sohbette geçmiyor; mimariyi tamamlamak için eklendi.
> Not: Bu fikir PDF'teki **8. AIOps ve Ağ Güvenliği** temasına uyuyor, 1. Tema'ya (Afet Asistanı ve Mesh Ağı) değil.

## 1. Özet

KentOps AI, belediye dijital servisleri için yapay zekâ destekli bir operasyon merkezidir (AIOps). Klasik bir
chatbot değildir. Belediye sistemlerinden gelen log, metrik, alarm ve deployment olaylarını toplar, ilişkili
alarmları tek bir olay altında birleştirir, olası kök nedeni kanıtları ve güven skoruyla gösterir ve operatöre
güvenli müdahale adımları önerir.

**Temalar:** akıllı IT operasyonları, yapay zekâ altyapıları, kamu hizmetlerinde verimlilik.

## 2. Hedefler ve hedef dışı konular

**Hedefler**
- Alarm fırtınasını az sayıda olaya indirmek (demo: 30–40 alarm → 3 olay).
- Kök nedeni kanıt ve güven skoruyla açıklamak.
- Onaylı runbook adımlarını RAG ile getirmek.
- Tamamen kurum içinde, lokal modellerle çalışmak (ham loglar dışarı çıkmaz).
- Olay sonrası postmortem taslağını otomatik üretmek.

**Hedef dışı**
- Yapay zekânın kendi başına değişiklik yapan komut çalıştırması. Sistem karar vermez, karar desteği sağlar.
- Mevcut izleme araçlarının yerini almak. KentOps onların üstünde bir katmandır.

## 3. Hedef kullanıcılar

- **Doğrudan:** belediye ve iştiraklerinin bilgi işlem, NOC/SOC ve nöbetçi operasyon ekipleri.
- **Dolaylı:** belediyenin dijital servislerini (ulaşım, otopark, ödeme, su, sosyal yardım) kullanan vatandaşlar.

## 4. Örnek senaryo

Aynı anda dört alarm gelir:
1. Otopark servisinin yanıt süresi yükseldi.
2. Vatandaş uygulamasında hata oranı arttı.
3. Veritabanı bağlantı havuzu doluyor.
4. Son deployment'tan sonra CPU kullanımı yükseldi.

KentOps bunları dört ayrı alarm olarak değil, tek olay olarak gösterir:

> **Muhtemel kök neden:** 14.32 deployment'ı sonrasında veritabanı connection leak. **Güven:** %87 (örnek değer)

Ardından ilgili runbook adımlarını sunar.

## 5. Mimari

```
 Belediye servisleri (vatandaş uygulaması, otopark, ödeme, veritabanı)
   │  log / metrik / trace / deployment olayları
   ▼
 OpenTelemetry Collector ──► Prometheus (metrik + alarm kuralları) ──► Grafana
   │
   ▼
 KentOps API (ASP.NET Core)
   ├─ Olay alımı ve normalizasyon
   ├─ PII maskeleme katmanı
   ├─ Ajan orkestratörü
   │    ├─ Incident Correlation Agent
   │    ├─ Root Cause Agent
   │    ├─ Runbook Agent
   │    ├─ Security Guard
   │    ├─ Cost Agent
   │    └─ Postmortem Agent
   ├─ Model Gateway ──► Ollama (Qwen2.5 / Llama, lokal)
   │                └─► Dış model (yalnızca maskelenmiş özet, isteğe bağlı)
   └─ SignalR hub ──► Operatör dashboard'u (canlı olay akışı)
   │
   ▼
 PostgreSQL + pgvector (veya Qdrant): olaylar, alarmlar, runbook'lar, geçmiş olay embedding'leri, audit log
```

Tüm sistem **Docker Compose** ile tek komutla ayağa kalkar.

### 5.1 Katmanlar

| Katman | Bileşen | Görev |
|---|---|---|
| Toplama | OpenTelemetry | Log, metrik ve trace toplama |
| Metrik / alarm | Prometheus + Grafana | Eşik tabanlı alarmlar, görselleştirme |
| Uygulama | ASP.NET Core | API, ajan orkestrasyonu |
| Canlı akış | SignalR | Dashboard'a gerçek zamanlı olay akışı |
| Veri | PostgreSQL | Olay geçmişi, alarmlar, runbook'lar, audit log |
| Vektör arama | pgvector veya Qdrant | Benzer geçmiş olay ve runbook araması |
| Model | Ollama (Qwen2.5 / Llama) | Lokal dil modelleri |
| Yönlendirme | Model Gateway | Lokal / dış model seçimi, maliyet ve gecikme ölçümü |
| Güvenlik | Kural tabanlı Security Guard | Tehlikeli komutları engelleme, onay akışı |
| Dağıtım | Docker Compose | Tek komutla kurulum |

## 6. Ajanlar

| Ajan | Girdi | Çıktı | Yöntem |
|---|---|---|---|
| **Incident Correlation** | Ham alarmlar | Olay (gruplanmış alarmlar) | Zaman penceresi + servis bağımlılık grafiği + deployment olayları (deterministik kurallar), ek olarak embedding benzerliği |
| **Root Cause** | Olay + ilgili log, metrik, deployment | Kök neden hipotezi, güven skoru, kanıt listesi | LLM, kanıtlara dayanarak açıklar ve sıralar |
| **Runbook** | Olay + kök neden | Onaylı müdahale adımları | RAG: geçmiş olaylar ve runbook arşivi |
| **Security Guard** | Önerilen komutlar | İzin / onay gerekir / engel | Kural tabanlı allowlist ve blocklist |
| **Cost** | Model çağrıları | Maliyet, gecikme, lokal/dış oranı | Gateway metrikleri |
| **Postmortem** | Olay zaman çizelgesi + aksiyonlar | Rapor taslağı | LLM ile özetleme |

**Tasarım ilkesi:** İlişkilendirmenin temeli zaman ve topolojiye dayanan deterministik kurallardır. LLM yalnızca
açıklama ve önceliklendirme katmanıdır.

## 7. Olay akışı

1. Servisler log, metrik ve trace üretir; OpenTelemetry toplar.
2. Prometheus eşik kuralları alarm üretir; alarmlar KentOps API'ye gelir.
3. Olay normalize edilir ve PII maskeleme katmanından geçer.
4. **Correlation Agent** alarmı açık bir olaya ekler ya da yeni olay açar.
5. **Root Cause Agent** kanıtları toplar, hipotez ve güven skoru üretir.
   - Güven eşiğin altındaysa öneri yerine "inceleme gerekli" gösterilir.
6. **Runbook Agent** uygun adımları getirir; **Security Guard** her adımı sınıflandırır.
7. Dashboard (SignalR) olayı, kanıtları ve adımları canlı gösterir.
8. Operatör öneriyi **onaylar, düzeltir ya da reddeder**. Geri bildirim sonraki önerileri iyileştirmek için saklanır.
9. Olay kapanınca **Postmortem Agent** rapor taslağı üretir. Tüm adımlar audit log'a yazılır.

## 8. Model Gateway

- İstekleri varsayılan olarak lokal modele (Ollama) yönlendirir.
- Gerektiğinde dış modele yalnızca **maskelenmiş özet** gönderilir; ham log asla gönderilmez.
- Her çağrı için maliyet ve gecikme ölçülür (Cost Agent'a veri sağlar).
- **Hedef:** model çağrılarının en az %70'i lokal modelle karşılanır; ham logların %100'ü kurum içinde kalır.

## 9. Güvenlik ve KVKK

**PII maskeleme:** T.C. kimlik no, telefon, e-posta, IP, plaka gibi veriler modele gitmeden maskelenir.

**Security Guard kuralları**
- Allowlist'teki okuma işlemleri otomatik çalışabilir.
- Değişiklik yapan her komut operatör onayı ister.
- Silme, drop, toplu yeniden başlatma gibi kritik komutlar tamamen engellenir.

**Prompt injection savunması:** Log içeriği modele talimat olarak değil, veri olarak verilir.

**Denetim:** Tüm öneriler ve aksiyonlar audit log'a yazılır.

## 10. Riskler ve önlemler

| Risk | Önlem |
|---|---|
| Yanlış kök neden (en büyük risk) | Güven skoru + kanıt gösterimi; eşik altında öneri yok; deterministik ilişkilendirme |
| Kişisel veri / KVKK | PII maskeleme; varsayılan tamamen lokal çalışma; ham log dışarı çıkmaz |
| Tehlikeli otomatik müdahale, kötüye kullanım | Allowlist, onay akışı, kritik komut engeli, audit log |
| Aşırı güven | Karar desteği, karar değil; operatör onayla / düzelt / reddet |

**Hata durumunda:** Operatör öneriyi tek tıkla reddedip manuel sürece döner. Yanlış öneri canlı sistemi
doğrudan etkilemez. Onaylı bir müdahale beklenmedik sonuç verirse runbook'taki geri alma (rollback) adımları
uygulanır ve olay Postmortem Agent tarafından kayda alınır.

## 11. Veri

- **Hackathon:** gerçekçi sentetik veri. Örnek bir belediye servis topolojisi (vatandaş uygulaması, otopark,
  ödeme, veritabanı); bu servislerin log, metrik ve alarm akışları; deployment olayları; örnek runbook'lar.
- **Gerçek ortam:** belediyenin mevcut izleme sistemlerine OpenTelemetry / Prometheus üzerinden bağlanma.
- (öneri) PDF'in 8. temasındaki **Loghub** log setleri, kök neden ve log özetleme testleri için kullanılabilir.

### 11.0 Demo uygulamaları (öneri, ayrıntı: `ibb-uygulama-secimi.md`)

Topoloji gerçek İBB uygulamalarından esinlenen 5 mini uygulamadır (frontend + backend, her biri OTel ile log basar):
**İstanbul Senin** (vatandaş uygulaması/SSO), **İstanbulkart Mobil** (ödeme), **İSPARK Mobil** (otopark),
**Mobiett** (ulaşım bilgi, bağımsız olay), **Alo 153 / Beyaz Masa** (şikayet, desktop operatör paneli).
Paylaşılan altyapı: PostgreSQL, sahte ödeme geçidi, SMS/OTP, Redis. Log depolama için **Loki** eklenir (§5 mimarisine).
Loglar şablon + deterministik senaryo üreticisiyle üretilir; her senaryonun altın etiket (gerçek kök neden) dosyası vardır.
İç topoloji varsayımdır, İBB'nin gerçek loglarını yansıttığı iddia edilmez.

### 11.1 Veri modeli (öneri)

| Tablo | Temel alanlar |
|---|---|
| `services` | id, ad, bağımlılıklar (servis grafiği) |
| `alerts` | id, servis, metrik, değer, eşik, zaman, incident_id |
| `deployments` | id, servis, sürüm, zaman |
| `incidents` | id, durum, açılış/kapanış, kök_neden, güven, kanıtlar (JSON) |
| `runbooks` | id, başlık, adımlar, embedding |
| `actions` | id, incident_id, komut, sınıf (izinli/onay/engelli), operatör, sonuç |
| `model_calls` | id, model, lokal_mi, token, maliyet, gecikme_ms |
| `audit_log` | id, aktör, işlem, zaman, detay |

## 12. Hackathon demosu ve ölçütler

Dashboard'a 30–40 sentetik alarm akıtılır. KentOps bunları üç olaya indirir, kök nedeni gösterir, runbook'u sunar.

| Ölçüt | Hedef |
|---|---|
| Alarm → olay | 40 → 3 |
| Olay başına inceleme süresi | ~8 dk → ~90 sn |
| Lokal model kullanımı | ≥ %70 |
| Dış modele gönderilmeyen ham log | %100 |

Bu değerler kanıtlanmış sonuç değil, demoda **ölçülecek hedeflerdir**.

## 13. İhtiyaçlar

- Lokal model için GPU'lu bir makine veya bulut kredisi.
- Mümkünse belediye operasyon ekiplerinden mentor geri bildirimi.
