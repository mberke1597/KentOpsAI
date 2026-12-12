# İBB Uygulama Seçimi ve Log Stratejisi

> Amaç: Uygulamanın kendisi değil, **ürettiği loglar** önemli. Seçilen 5 uygulama, birbirine bağlı olduğu için
> korele log analizi (kök neden, olay birleştirme) yapılabilmeli.
> Not: İBB'nin iç mimarisi herkese açık değil. Aşağıdaki servis bağımlılıkları **gerçek uygulamaların
> işlevlerinden çıkarılmış varsayımlardır**, İBB'nin gerçek loglarını veya topolojisini yansıttığını iddia etmeyiz.

## 1. Taranan gerçek İBB uygulamaları

| Uygulama | Sahibi | Platform | Ne yapar | Korelasyon uygunluğu |
|---|---|---|---|---|
| **İstanbul Senin** | İBB | Mobil + web | İBB'nin "süper uygulaması"; tek hesapla İBB ve iştirak servislerine giriş (SSO), İSPARK doluluk, İBB Wi-Fi, Askıda Fatura | Yüksek: tüm servislerin önünde duran giriş katmanı |
| **İstanbulkart Mobil** | BELBİM | Mobil | QR ile ulaşım ödemesi, bakiye yükleme, dijital kart | Yüksek: ödeme, bankalar, banka dışı hesap |
| **İSPARK Mobil** | İSPARK | Mobil | Otopark arama, doluluk, ödeme, abonelik | Yüksek: ödeme + sensör/otomasyon verisi |
| **Mobiett** | İETT | Mobil | Otobüs canlı konum, hat/durak bilgisi, tahmini varış | Orta-yüksek: bağımsız AVL veri akışı, "ikinci olay" için ideal |
| **Alo 153 / Beyaz Masa (Çözüm Merkezi)** | İBB | Web + çağrı merkezi, operatör paneli (desktop) | Vatandaş şikayet ve talep kaydı, 7/24 | Yüksek: diğer servislerin bozulmasını **insan tarafı** belirtisi olarak gösterir |
| İBB CepTrafik | İBB | Mobil | Trafik yoğunluğu, kamera, İSBİKE noktaları | Orta: veri akışı var ama ödeme/oturum yok |
| İSBİKE, Metro İstanbul, Şehir Hatları | İBB iştirakleri | Ayrı uygulama bulunamadı | Haritada nokta olarak görünüyor | Düşük |
| İBB Etkinlik, Kültür, Miniatürk, Tiyatro, Eczane | İBB | Mobil | İçerik odaklı | Düşük: ilişki ve hata zinciri zayıf |

## 2. Seçilen 5 uygulama

Spec'teki "vatandaş uygulaması, otopark, ödeme, veritabanı" senaryosuna birebir oturuyor.

| # | Simüle edilen servis | Spec'teki rolü | Platform | Backend dili (öneri) | Frontend |
|---|---|---|---|---|---|
| 1 | **İstanbul Senin** | Vatandaş uygulaması, SSO/gateway | Mobil (web görünümü) | Node.js (Express) | Mobil boyutlu basit HTML |
| 2 | **İstanbulkart Mobil** | Ödeme | Mobil | Go | Mobil boyutlu basit HTML |
| 3 | **İSPARK Mobil** | Otopark | Mobil | Python (FastAPI) | Mobil boyutlu basit HTML |
| 4 | **Mobiett** | Ulaşım bilgi (bağımsız AVL akışı) | Mobil | Java (Spring Boot) veya Node | Mobil boyutlu basit HTML |
| 5 | **Alo 153 / Beyaz Masa** | Şikayet toplama, operatör paneli | **Desktop web** (operatör) + vatandaş formu | C# (ASP.NET Core minimal API) | Masaüstü HTML panel |

Ortak paylaşılan altyapı (korelasyonun asıl kaynağı): **PostgreSQL**, **Ödeme Geçidi (sahte banka)**,
**SMS/OTP servisi**, **Redis**. Bunlar ayrı konteyner olarak çalışır, onlar da log basar.

Frontend'ler gerçek mobil uygulama olmak zorunda değil. Mobil ekran boyutunda basit HTML sayfalar yeterli.
Frontend'in işi, tarayıcı tarafı log (JS hata, yavaş sayfa) ve trace başlatmak.

### Bağımlılık grafiği

```
 Senin (SSO) ──► İstanbulkart ──► Ödeme Geçidi ──► (sahte banka)
     │                │                 ▲
     │                └──► PostgreSQL   │
     └──► İSPARK ───────────────────────┘
              └──► PostgreSQL (paylaşılan havuz)

 Mobiett ──► AVL besleme (bağımsız)   ──► Redis
 Beyaz Masa ◄── vatandaş şikayetleri (diğer servislerin bozulmasının gecikmeli belirtisi)
```

## 3. Hazır senaryolar (3 olay, 30–40 alarm)

| Olay | Kök neden | Etkilenen servisler | Beyaz Masa belirtisi |
|---|---|---|---|
| **A. İSPARK v2.14.0 deployment'ı sonrası connection leak** | İSPARK bağlantıyı kapatmıyor, havuz doluyor | İSPARK gecikme/5xx, paylaşılan DB'de bekleme, İstanbul Senin'de otopark kartı hatası | "Otopark ödemesi yapılamıyor" şikayet artışı |
| **B. Ödeme geçidi zaman aşımı** | Banka tarafı yavaşlama | İstanbulkart bakiye yükleme hatası, İSPARK ödeme hatası, retry fırtınası | "Karta para yüklenmiyor" |
| **C. Mobiett AVL veri gecikmesi** | Konum akışı durdu, Redis'teki veri bayat | Mobiett "tahmini varış" yanlış; diğerleri sağlıklı | "Otobüs konumu yanlış" (az sayıda) |

C bilerek **ilgisiz** bir olay: ilişkilendirme motorunun yanlışlıkla bunu A/B ile birleştirmediğini ölçeriz.
Ayrıca A ile B zamansal olarak kısmen çakışır; "aynı zamana denk gelen iki ayrı kök neden" zor vakadır.

> **Uygulama durumu (loggen):** A ve B `loggen/generate_ispark.py`, İstanbulkart tarafı `loggen/generate_istanbulkart.py` ile üretiliyor.
> İstanbulkart script'i B'yi paylaşır (aynı banka geçidi) ve kendi olayını ekler: **D. qr-service v1.9.0 QR token'larını TTL'siz yazar,
> Redis dolar (OOM), QR üretimi çöker; rollback tek başına çözmez, Redis temizlenmeli.** C (Mobiett) henüz yok.
> Ayrıntı ve `--demo` modu: `loggen/README.md`.

## 4. Ortak log şeması (OpenTelemetry)

Korelasyon, her servisin aynı alanları basmasına bağlıdır. OTel Log Data Model alanları kullanılır.

| Alan | Örnek | Neden gerekli |
|---|---|---|
| `Timestamp` | 2026-12-12T14:32:07.412Z | Zaman penceresi |
| `SeverityText` | ERROR | Önceliklendirme |
| `service.name`, `service.version` | ispark-api, 2.14.0 | Deployment ile eşleştirme |
| `TraceId`, `SpanId` | 4bf92f35... | Servisler arası **kesin** bağ |
| `deployment.id` | dep-20261212-1432 | Olay öncesi değişiklik |
| `http.route`, `http.status_code`, `duration_ms` | POST /parking/pay, 504, 30012 | Belirti |
| `db.pool.active / max` | 50 / 50 | Kök neden kanıtı |
| `peer.service` | payment-gateway | Bağımlılık yönü |
| `error.type`, `message` | PoolExhausted | Metin kanıtı |
| `user.hash`, `session.id` | maskeli | PII yok; oturum bazlı bağ |
| `client.type` | android / ios / web | Platform kırılımı |

Gerçekçilik için: TCKN, telefon, plaka, IP gibi alanlar logda **maskesiz sahte veri** olarak da bulunmalı
ki PII maskeleme katmanı test edilebilsin (spec §9).

## 5. Sentetik log üretim yöntemi

Saf LLM ile satır satır log üretmek yavaş, tutarsız (trace_id, sıra) ve pahalı. Önerilen yaklaşım:

1. **Yapay zekâ senaryo ve şablon üretir:** her servis için gerçekçi log mesaj şablonları, hata mesajları,
   normal/anormal dağılımlar (JSON/YAML).
2. **Deterministik üretici** (Python script) şablonlarla zaman çizelgesini oynatır: normal trafik, bozulma
   başlangıcı, yayılım gecikmeleri, retry fırtınası. Her istek zincirinde aynı `TraceId` kullanılır.
3. Çıktı iki yoldan verilir: (a) gerçek uygulamalar yük altında çalıştırılıp OTel ile toplanır, (b) üretici
   doğrudan OTLP ile Collector'a basar. İkisi aynı şemayı kullanır.
4. Her senaryo için bir **altın etiket dosyası** (gerçek kök neden, etkilenen servisler, zaman) tutulur.
   AI analizinin doğruluğu buna göre ölçülür.
5. Gerçekçilik kontrolü: Loghub (Apache, HDFS, OpenSSH) mesaj tarzı ile karşılaştırma; log hacmi dağılımı
   (gündüz yoğun, gece düşük, sabah/akşam ulaşım zirvesi).

## 6. Spec'e önerilen araç değişiklikleri

| Konu | Mevcut spec | Öneri | Gerekçe |
|---|---|---|---|
| Log depolama | Yok (Prometheus yalnızca metrik) | **Grafana Loki** (+ isteğe bağlı Tempo) | Spec'te loglar için depo yok. Loki, Grafana ile doğal bağlanır, OTLP log kabul eder |
| Toplama | OpenTelemetry | Aynı (OTel Collector, OTLP) | Değişmez |
| Servis dilleri | Belirtilmemiş | Node, Go, Python, Java/C# karışık | Ideas.docx: "farklı programlama dilleri"; OTel SDK hepsinde var |
| Gerçeklik | Sentetik veri | Gerçek çalışan mini uygulamalar + senaryo üretici | Collector'dan geçen gerçek telemetri, jüri için daha inandırıcı |

## Kaynaklar

- [İBB hizmetleri mobil uygulamalarda](https://www.ibb.istanbul/arsiv/29286/ibb-hizmetleri-mobil-uygulamalarda)
- [Faydalı Mobil Uygulamalar, Her Yaşta Dijital](https://heryastadijital.ibb.istanbul/blog/detay/9/faydali-mobil-uygulamalar)
- [İstanbul Senin](https://istanbulsenin.istanbul/?org=)
- [İstanbulkart mobil dönemi](https://www.globaltechmagazine.com/2023/11/22/ulasimda-istanbulkart-mobil-donemi/)
- [Ulaşım Tamamen Dijitalleşti, İstanbul Senin](https://services.ibb.gov.tr/istanbulsenin/ulasim-tamamen-dijitallesti/)
- [İSBAK kataloğu (İSPARK otomasyonu, Otobüsüm Nerede, ATİS)](https://www.isbak.istanbul/wp-content/uploads/2024/01/isbak_Katalog_4Yil.pdf)
- [İBB Açık Veri Portalı](https://data.ibb.gov.tr/dataset?page=6)
