# Açık API incelemesi: apis.md doğrulaması ve yeni kaynaklar

> Tarih: 2026-12-12. Yöntem: her uç noktaya tek, salt okunur GET (IETT için tek okuma amaçlı `Get...` SOAP çağrısı), host başına en fazla birkaç istek,
> çağrılar arasında 1 sn bekleme. Yazma metodu çağrılmadı, anahtar/kayıt gerektiren hizmetlere üye olunmadı.
> Not: uç noktalar tek bir ana (12 Aralık 2026 17:40-18:20) denendi; "çalışıyor" yalnızca o ana dair.

## 1. Kısa cevap: "Loglar API'den mi geliyor?"

**Hayır, loglar API'den gelmiyor; sizin okumanız doğru.** Ayrıntı ve kanıt `loggen-e2e-test.md` içinde. Özet:

- `generate_ispark.py` / `generate_istanbulkart.py` çalışırken **hiç ağ isteği yapmıyor**; `urllib` yalnızca OTLP gönderiminde kullanılıyor.
  `common.py` içinde `api.ibb.gov.tr`'ye giden tek bir çağrı yok. Girdi olarak `loggen/data/` altındaki 3 JSON anlık görüntüsünü okuyor.
- Gerçek olan: otopark adları/kapasiteleri/tarifeleri (`ispark_parks.json`, `ispark_tariffs.json`) ve saatlik yük şekli (`traffic_index_hourly.json`).
  Sahte olan: her log satırı, istek, hata, süre, trace, kullanıcı, servis topolojisi. Yani "gerçek veriyle tohumlanmış simülasyon".
- İSTANBULKART tarafında zaten gerçek API yok (BELBİM yalnızca dosya yayımlıyor); orada gerçek olan yalnızca trafik indeksi şeklidir.
- Aynı seed ile çıktı birebir tekrarlanıyor (bilinçli), yani canlı veri hiçbir şeyi etkilemiyor.

Bu bir kusur değil, doğru tasarım: demo için kontrollü kök neden (ground truth) gerekiyor. Ama "gerçek API'den log" iddiasında bulunmayın.

## 2. apis.md doğrulaması

Sütunlar: Anahtar = gerekli mi; Sonuç = bugün (2026-12-12) gözlenen.

### 2.1 Doğrulanan ve çalışan

| Uç nokta | Sonuç | Not |
|---|---|---|
| `GET api.ibb.gov.tr/ispark/Park` | ✅ 200, JSON, 0,5 sn | Anahtar yok. **233 kayıt** (apis.md ve `loggen/data` 234; canlıda biri azalmış, önemsiz sapma). `emptyCapacity` canlı: toplam boş yer 41.356; `isOpen=1` olan 209 |
| `GET .../ispark/ParkDetay?id=3068` | ✅ 200, 0,15 sn | `updateDate: "12.12.2026 17:40:01"` : yani veri gerçekten **canlı** (dakikalık sensör). Tarife metni, `monthlyFee`, `areaPolygon` var |
| `GET .../ispark-bike/GetAllStationStatus` | ⚠️ 200 ama `dataList: []` | apis.md doğru söylüyor: boş. Kullanılamaz. `POST GetStationStatus` çağrılmadı (apis.md "kapalı" diyor) |
| `GET .../iett/FiloDurum/SeferGerceklesme.asmx?wsdl` | ✅ 200, 28 KB WSDL | WSDL'de `AuthHeader(Username,Password)` var **ama zorunlu değil**: `GetHatOtoKonum_json(HatKodu=500T)` başlıksız çağrıldı, canlı araç konumları döndü (`son_konum_zamani 2026-12-12 17:42:53`). apis.md'deki "gerekliliği doğrulanmadı" belirsizliği çözüldü: **anahtar gerekmiyor** |
| `GET .../MetroIstanbul/api/MetroMobile/V2/GetServiceStatuses` | ✅ 200, JSON, 35 KB | Yalnızca **4 hat**; `UpdateDate` değerleri 2026-10-19 (T3 "işletmeye kapalı"), 2026-12-07, 2026-12-12. Yani hizmet mesajı gerçek ama veri kümesi küçük ve bayat |
| `GET .../MetroIstanbul/api/MetroMobile/V2/GetTicketPrice/TR` | ✅ (apis.md 📄 idi) | Güncel bilet fiyatı (Tam 46,20 ₺ vb.). Tarife tutarlılığı için kullanılabilir |
| `GET .../tkmservices/api/TrafficData/v1/TrafficIndexHistory/1/H` | ✅ 200, **XML**, 0,12 sn | apis.md'nin XML notu doğru. Son saatin değeri `2026-12-12T17:00 → 83`. Saatlik, gerçek zamanlı güncelleniyor |
| `GET .../web/api/junction` | ✅ 200, 283 KB | Kavşak listesi (`JunctionNo`, ad, X/Y). Kullanışsız büyüklükte ama doğru |
| `GET .../havakalitesi/.../GetAQIStations` | ✅ 200, 28 istasyon | Doğru |
| `GET .../havakalitesi/.../GetAQIByStationId?StationId=..&StartDate=11.12.2026 00:00:00&EndDate=12.12.2026 00:00:00` | ✅ **parametre biçimi bulundu** | apis.md "parametre biçimi bilinmiyor" diyordu. Saatlik PM10/SO2/O3/NO2/CO ve AQI döndü. 📄 → ✅ |
| CKAN `package_search`, `package_show` | ✅ | 577 veri seti, 41 "API" biçimli kayıt: apis.md sayıları birebir tutuyor. Lisans id `ibb-license` |
| `halfiyatlaripublicdata.ibb.gov.tr/swagger/ui/index` | ✅ 200 (Swagger UI açılıyor) | JSON tanımı için `/swagger/docs/v1` denendi, bağlantı kesildi; yol bilinmiyor. İşimize yaramaz |
| `sehirharitasiapi.ibb.gov.tr/` | ✅ 200 HTML | apis.md doğru: web uygulaması, REST yok |
| İSKİ `dam_occupancy.csv` | ✅ 200, 124 KB CSV | 2005'ten günlük, 3 sütun (`DATE`, `GENERAL_DAM_OCCUPANCY_RATE`, `GENERAL_DAM_RESERVED_WATER`). Statik dosya, canlı değil |

### 2.2 Yanlış, ölü veya doğrulanamayan

| Kayıt | Durum | Düzeltme önerisi |
|---|---|---|
| `GET api.ibb.gov.tr/teas/api/open_data` (yol bakım) | ❌ **404 (nginx)** | CKAN kaydı (`yol-bakim-web-servisi`) aynı adresi veriyor; kök yol 404. Belge PDF'inde asıl yol/parametre var, indirilmedi. "📄 doğrulanmadı, kökte 404" olarak işaretleyin |
| `GET .../MetroIstanbul/Help` | ❌ 404 | apis.md zaten bunu not etmiş; CKAN `GetFaultyEquipmentDetails` kaydı da bu Help adresini "API" olarak veriyor, yani resmi yardım sayfası ölü |
| `GET .../MetroIstanbul/.../GetFaultyEquipmentDetails` | ⚠️ **GET → 405** | apis.md "GET" diyor. Metot GET kabul etmiyor, büyük olasılıkla POST (gövde biçimi bilinmiyor; yazma olabileceği için denenmedi). "Gerçek arıza mesajı için iyi" önerisi şu an **doğrulanamadı** |
| Metro `GetServiceStatuses` "gerçek arıza metni iyi" | ⚠️ kısmen | Çalışıyor ama 4 kayıt ve bayat: demo içerik zenginliği için yetersiz |
| "İETT… saatlik istek sınırı… hızlı çağrıda 503" | ❓ doğrulanamadı | 5-6 çağrıda hiç 429/503 görmedik. Resmi sınır belgesi bulunmadı. Düşük hızda (≤1 istek/5 sn) kalın |
| İETT `HatDurakGuzergah`, `PlanlananSeferSaati`, `Duyurular`, `AracOzellik`, `ibb.asmx`, `ibb360.asmx` | 📄 doğrulanmadı | Yalnızca `SeferGerceklesme.asmx` çağrıldı. Diğerleri CKAN'da "API" kaydı olarak listeli (kayıt varlığı doğrulandı) |
| Metro'nun 📄 olan diğer ~20 metodu | 📄 doğrulanmadı | Yalnızca `GetServiceStatuses` ve `GetTicketPrice` çağrıldı |
| `ispark-bike/GetStationStatus` (POST) | ❓ denenmedi | Zaten "kapalı" |
| "Rate limit yok/var" | ❓ | İBB hiçbir limit yayımlamıyor (portal yaklaşık 20 ardışık çağrıda yavaşlamadı) |

### 2.3 apis.md'nin kaçırdığı, İBB portalındaki kayıtlar (CKAN taraması)

| Veri seti (CKAN adı) | Tür / güncellik | Ne işe yarar |
|---|---|---|
| `ulasim-yonetim-merkezi-trafik-duyurulari-verisi` | dosya, son güncelleme 2026-12-07 | UYM trafik duyuru **metinleri**: yol kapanması, kaza, bakım. Ulaşım/otopark uygulamasında "dış olay" ve gerçekçi duyuru metni |
| `asya-bolgesi-plansiz-elektrik-kesintileri`, `avrupa-bolgesi-plansiz-elektrik-kesintileri` | dosya, 2026-10-19 | Gerçek kesinti örüntüsü: "dış altyapı arızası" olayları için ilham |
| `iski-ilce-bazinda-susuzluk-sikayet-ve-cevap-sayilari`, `iski-ilce-ve-mahalle-bazli-...-su-ariza-sayisi`, `ilcelere-gore-iski-abone-sayilari`, `iski-ilce-bazli-cagri-sayisi-ve-cozum-orani` (2026-02) | dosya | **Su faturası** uygulaması için ilçe başına abone ve arıza dağılımı: gerçekçi kullanıcı/ilçe ağırlıkları |
| `ibb-cozum-merkezi-basvuru-sayilari`, `cozum-merkezi-153-istatistikleri` (2026-04) | dosya | Beyaz Masa / "vatandaş" şikayet hacmi; ay/sektör dağılımı |
| `hava-kalitesi-istasyon-olcum-sonuclari-web-servisi` | API ✅ | Yukarıda, çalışıyor |
| `istanbul-da-son-bir-yilda-gerceklesen-depremler` | dosya (2024) | Eski; canlı için AFAD (aşağıda) |
| `meteoroloji-gozlem-istasyon-konumlari` | dosya | İstasyon konumu; canlı hava için Open-Meteo yeterli |
| İGDAŞ: yalnızca toplu dosyalar (abone sayısı, tüketim) | dosya | **Canlı İGDAŞ API yok.** Hackathon için değersiz |
| `datastore_active` | kontrol edilemedi | CKAN `datastore_search` ile sorgulanabilir kaynak sayısı çıkarılamadı (arama bu alanı desteklemedi) |

Genel: İBB'nin canlı REST API'leri otopark, İETT (SOAP), Metro, TKM trafik, hava kalitesi ile sınırlı. Su (İSKİ), gaz (İGDAŞ), BELBİM, Beyaz Masa için **canlı API yok**, yalnızca dosya.

## 3. Yeni kaynaklar (İBB dışı ve ek)

Hepsi 2026-12-12'de tek GET ile denendi. "Anahtar" sütununda "yok" yazanlarda üyelik gerekmedi.

| Kaynak | Adres | Anahtar | Limit | Lisans | Örnek alanlar | Durum |
|---|---|---|---|---|---|---|
| **Open-Meteo** tahmin | `https://api.open-meteo.com/v1/forecast?latitude=41.01&longitude=28.97&hourly=temperature_2m,precipitation,wind_speed_10m` | yok | yanıt başlığı: `X-RateLimit-Limit=600/dk`; ticari olmayan kullanım için günlük limitler docs'ta | Veri CC BY 4.0 (open-meteo.com'a atıf); ticari kullanım ücretli | `hourly.time`, `temperature_2m`, `precipitation`, `wind_speed_10m` | ✅ |
| **Open-Meteo** arşiv | `https://archive-api.open-meteo.com/v1/archive?...&start_date=..&end_date=..` | yok | aynı | aynı | geçmiş saatlik hava | ✅ |
| **AFAD deprem** | `https://deprem.afad.gov.tr/apiv2/event/filter?start=..&end=..&minmag=2.5&limit=3` | yok | yayımlanmamış | AFAD kullanım şartları (kamu verisi, atıf) | `eventID`, `magnitude`, `latitude`, `longitude`, `depth`, `province`, `date` | ✅ resmi, JSON |
| Kandilli (üçüncü taraf sarmalayıcı) | `https://api.orhanaydogdu.com.tr/deprem/kandilli/live` | yok | yok | **resmi değil**, tek kişinin servisi | `title`, `mag`, `depth`, `geojson` | ✅ çalışıyor ama güvenilmez; AFAD varken gerek yok |
| **Nager.Date** resmi tatiller | `https://date.nager.at/api/v3/PublicHolidays/2026/TR` | yok | yayımlanmamış, hafif | MIT, açık kaynak | `date`, `localName`, `global`, `types` | ✅ Bayramlar dahil. (Arife yarım günleri görünmeyebilir, kontrol edin) |
| **GitHub Status** | `https://www.githubstatus.com/api/v2/incidents.json` | yok | yok | Atlassian Statuspage genel arayüzü | `name`, `status`, `created_at`, `incident_updates[]` (investigating → identified → resolved), etkilenen `components` | ✅ 300 KB |
| **Cloudflare Status** | `https://www.cloudflarestatus.com/api/v2/incidents.json` | yok | yok | aynı | aynı şema | ✅ |
| **OpenAI Status** | `https://status.openai.com/api/v2/incidents.json` | yok | yok | aynı | aynı şema | ✅ |
| USGS depremler | `https://earthquake.usgs.gov/fdsnws/event/1/query?format=geojson&...` | yok | yok | kamu malı | GeoJSON | ✅ ama AFAD daha uygun |
| TCMB EVDS (kur, enflasyon) | `https://evds2.tcmb.gov.tr/` | **anahtar gerekli** | – | – | – | Sayfa açılıyor; üyelik/anahtar gerekiyor, **denenmedi**. Ödeme uygulaması için kur gerekmez |
| OpenWeatherMap | `openweathermap.org/api` | **anahtar gerekli** | – | – | – | Üye olunmadı; Open-Meteo yerini tutuyor |
| MGM (Meteoroloji) | `mgm.gov.tr` | resmi açık API yok; mobil uygulamanın iç uçları belgelenmemiş | – | – | – | **Önermiyoruz**, Open-Meteo yeterli |

Bilgi-uyarısı: Open-Meteo ücretsiz katmanının günlük limitleri ve ticari kullanım koşulları ve AFAD kullanım şartları sayfalarda kontrol edilmedi; yalnızca yanıtlar ve başlıklar gözlendi. Sunumda atıf verin.

Ek, **denenmeyen** ama bilinen kamusal kaynaklar (internet araması yapılmadı, hafızadan; kullanmadan önce doğrulayın): `danluu/post-mortems` GitHub deposu (yayımlanmış gerçek post-mortem bağlantıları), `k8s.af` (Kubernetes arıza hikâyeleri), Google SRE kitabı örnek post-mortem'leri.

## 4. Ne işimize yarar (KentOps'ta somut kullanım)

| Fikir | Kaynak | Değer | Çaba | Not |
|---|---|---|---|---|
| **A. Gerçek yük şekli: hafta içi/hafta sonu/tatil** | TKM saatlik indeks (zaten kullanılıyor) + Nager.Date tatil günleri | Bayram gününü Pazar profiline bağlamak; "tatil günü düşük trafik" anomali tespitinde yanlış alarm üretmesin diye gerçekçilik | **~1-2 sa** | `build_profile`'a `holiday` bayrağı; tatil listesi `data/`'ya sabit dosya olarak (çağrı yok) |
| **B. Canlı üst akış çağrısı (kontrollü)**: otopark app'i gerçekten `ispark/Park`'ı arasın | İSPARK | Gerçek gecikme/durum kodu/zaman aşımı loglara girer; "dış bağımlılık yavaş" olayı bir kısmı gerçek olur | **~2-3 sa** | Aşağıdaki kurallara bakın |
| **C. Ulaşım app'i gerçekten İETT'ye sorsun** | İETT `GetHatOtoKonum_json` (anahtarsız) | Mobiett benzeri app için gerçek araç konumu, gerçek JSON gövde boyutu, gerçek SOAP hata biçimi | **~3-4 sa** | SOAP→JSON ince adaptör gerekir; en gerçekçi ama en çok iş |
| **D. Gerçek olay anlatısı külliyatı** | GitHub/Cloudflare/OpenAI status JSON | Skill-card/postmortem üretiminin değerlendirmesi için gerçek "investigating → identified → resolved" zaman çizelgeleri; ajanın özet kalitesini ölçmek | **~2 sa** | Log değil, olay metni. Ground truth yok (kök neden metinde yazıyor) |
| **E. Tohum yenileme betiği** | `ispark/Park`, `ParkDetay` (233 çağrı, 1/sn ≈ 4 dk) | `data/` anlık görüntüsünü tüm otoparkların tarifesiyle tamamlamak (şu an 15 tarife, kalanı "ödünç") | **~1 sa** | Çıkan veri commit'lenir; çalışma zamanında çağrı yok |
| F. Hava durumu ile korele yük | Open-Meteo | "Yağmur → trafik/otopark talebi ↑" ikinci dereceden korelasyon; LLM'in yanlış korelasyona kapılıp kapılmadığını sınamak | ~2 sa | Gösterişli ama kanıtı zayıf; opsiyonel |
| G. Deprem anında yük artışı | AFAD | Demo "gerçek olay" hissi; güvenilir tetik ama deprem nadir; olayı sahte üretmek zaten mümkün | ~2 sa | **Atlayın**, mantığı gösterişten ibaret |

### Canlı API çağrısı (B/C) için kurallar

1. Çağrı oranı düşük ve önbellekli: ≥10 sn'de bir, `Park` yanıtı 1-2 dk önbellekte. İBB'ye yük bindirmeyin.
2. Etiketleyin: `kentops.upstream=live` ve `peer.service=ispark-api`. Böylece "gerçek yavaşlık" ile "chaos enjekte yavaşlık" ayırt edilir.
3. Zaman aşımı + devre kesici + **çevrimdışı yedek**: API cevap vermezse `data/ispark_parks.json` anlık görüntüsü kullanılsın. Canlı API demo günü çökerse sahne çökmemeli.
4. **Chaos yine de ground truth'u verir.** Gerçek API'nin kendiliğinden yavaşlaması kontrolsüz bir olaydır; `labels.json`'a girmez. Ajanın bunu "gürültü" olarak ayırması iyi bir test, ama ölçümde puan düşürmemeli: demo günü canlı çağrıyı kapatan bir bayrak (`UPSTREAM_MODE=snapshot`) bulundurun.
5. İşe yaramayacağı yer: İstanbulkart (canlı API yok), Beyaz Masa, su faturası (canlı API yok).

## 5. Önerimiz (sıralı)

1. **Önce loggen'i sözleşmeye hizalayın** (`loggen-e2e-test.md` §5): `kentops.team`, `service.namespace=demo-city`, `deployment.environment=demo`, `kentops.synthetic=true`, `event.name`, zaman damgalarını "şimdiye kaydırma" ve bir `--follow` (gerçek zamanlı yayın) modu. Bunlar yoksa Phase 2 alarm kuralları ve ekip bazlı Loki sorguları loggen verisine çalışmaz. **~3-4 sa. En yüksek öncelik.**
2. **E (tohum yenileme) + A (tatil)**: ucuz, risksiz, gerçekçiliği artırır. ~2-3 sa toplam.
3. **B (otopark canlı çağrı)**, yukarıdaki kurallarla. ~2-3 sa. Sunumda "gerçek İBB API'sinden gelen gecikme loga yansıyor" cümlesi güçlüdür ve yalan değildir.
4. **D (status page olay külliyatı)**: ajan çıktısının kalitesini ölçmek için hafif ve bağımsız. ~2 sa.
5. **C (İETT SOAP)** yalnızca ulaşım app'i ekibi vakit bulursa. ~3-4 sa.
6. Yapmayın: Kandilli sarmalayıcı, MGM, EVDS, OpenWeather (anahtar/belirsiz), İSBİKE (boş), Metro `GetFaultyEquipmentDetails` (GET çalışmıyor), İGDAŞ/BELBİM canlı API arayışı (yok), AFAD tetikli olaylar.

### apis.md için önerilen düzeltmeler (Menesay uygulasın)

- İSPARK `Park` kayıt sayısını "233-234 (canlıda değişiyor)" yapın.
- İETT: "AuthHeader zorunlu değil, `GetHatOtoKonum_json` anahtarsız çalıştı (2026-12-12)" ekleyin.
- Hava kalitesi `GetAQIByStationId` biçimini ekleyin: `?StationId={Id}&StartDate=dd.MM.yyyy HH:mm:ss&EndDate=...` ✅.
- Metro `GetFaultyEquipmentDetails`: "GET 405; POST olabilir" ve `GetServiceStatuses` için "4 hat, bayat" notu. Metro `GetTicketPrice/TR` ✅.
- `teas/api/open_data`: ❌ kökte 404.
- Yeni kaynaklar bölümü: Nager.Date, Open-Meteo, AFAD, status page API'leri (§3), eksik CKAN veri setleri (§2.3).
- "Rate limit" için "yayımlanmamış, 20 ardışık çağrıda sorun yok" yazın; "hızlı çağrıda 503" iddiasının doğrulanmadığını koruyun.
