# İBB Public API'ları

> Tarama tarihi: 2026-12-12. Kaynak: İBB Açık Veri Portalı (CKAN) kayıtları + canlı denemeler.
> Kullanım amacı: `loggen/` script'lerinde gerçekçi veri (otopark, hat, istasyon, trafik) ve gerçekçi istek/hata örüntüsü için.
>
> **Doğrulama durumu**
> - ✅ = bu oturumda canlı çağrıldı, yanıt alındı.
> - 📄 = portal kaydında API olarak listeli, tek tek çağrılmadı.
> - ⚠️ = çalışmıyor, resmi değil veya belirsiz.
>
> Genel notlar: `api.ibb.gov.tr` servislerinin çoğu anahtar istemeden çağrılıyor (İETT SOAP için WSDL'de bir `AuthHeader`
> tanımı var, gerekliliği doğrulanmadı). Lisans: İBB Açık Veri Lisansı. Topluluk kaynaklarında İETT için saatlik istek
> sınırı ve hızlı çağrıda 503 bildiriliyor, resmi belgede doğrulamadım. Yazma yapan metotları (`Set...`) çağırmayın.

---

## 1. İSPARK (otopark)  ← `loggen/generate_ispark.py` doğrudan kullanıyor

| Durum | Adres | Ne işe yarar |
|---|---|---|
| ✅ | `GET https://api.ibb.gov.tr/ispark/Park` | Tüm İSPARK otoparklarının listesi: `parkID`, ad, `lat/lng`, `capacity`, `emptyCapacity`, `workHours`, `parkType`, `freeTime`, `district`, `isOpen` (234 kayıt) |
| ✅ | `GET https://api.ibb.gov.tr/ispark/ParkDetay?id={parkID}` | Tek otopark detayı: yukarıdakilere ek olarak `updateDate`, `monthlyFee`, `tariff` (saatlik tarife metni), `address`, `areaPolygon`. Örnek: `?id=3068` |
| ✅ ⚠️ | `GET https://api.ibb.gov.tr/ispark-bike/GetAllStationStatus` | İSBİKE tüm istasyonlar. Çağrı 200 dönüyor ama `dataList` **boş**; portal "geçici olarak kullanıma kapatıldı" diyor |
| ⚠️ | `POST https://api.ibb.gov.tr/ispark-bike/GetStationStatus` | İSBİKE istasyon durumu (istasyon bilgisi gövdede). Aynı şekilde kapalı |

Belgeler: [İspark Web Servis Kullanım Dokümanı](https://data.ibb.gov.tr/dataset/9e802576-3fad-4af2-ad87-66291b64efb9/resource/eed8ffef-b80a-48ce-bbae-a1edfce4c51e/download/tr_ispark-web-servis-kullanm-dokuman_v1.0.pdf)

İpucu: `ParkDetay.tariff` gerçek tarife içeriyor (örn. "0-1 Saat : 110,00; 1-2 Saat : 140,00"). Ödeme loglarındaki tutarları
bununla tutarlı üretebiliriz.

---

## 2. İETT (otobüs), SOAP/ASMX

Hepsi SOAP/ASMX; metotların çoğunun `_XML` ve `_json` (JSON metni dönen) varyantı var. CORS yok, tarayıcıdan çağrılamaz.

| Durum | WSDL adresi | Ne işe yarar |
|---|---|---|
| ✅ | `https://api.ibb.gov.tr/iett/FiloDurum/SeferGerceklesme.asmx?wsdl` | Anlık filo ve sefer gerçekleşme. WSDL'deki metotlar: `GetFiloDurum`, `GetFiloAracKonum` (tüm araç konumları), `GetHatOtoKonum(HatKodu)` (bir hattın canlı araçları), `GetPlanaUyum`, `GetSeferZayi`, `GetKaza`/`GetKazaLokasyon`, `GetKaraKutu*`, `GetYolcuBilgilendirme`, `GetYolcuTalep`, `GetBozukSatih`, `GetUzulsuzKartKullanim`, `GetOtsPlanlananKm`, `GetOas*` |
| 📄 | `https://api.ibb.gov.tr/iett/UlasimAnaVeri/HatDurakGuzergah.asmx?wsdl` | Hat, durak, hattın durakları, hat güzergâhı, garaj (`GetHat`, `GetDurak`, `GetGaraj`...) |
| 📄 | `https://api.ibb.gov.tr/iett/UlasimAnaVeri/PlanlananSeferSaati.asmx?wsdl` | Hat için planlanan sefer saatleri (ana duraktan kalkış) |
| 📄 | `https://api.ibb.gov.tr/iett/UlasimDinamikVeri/Duyurular.asmx?wsdl` | Hatlara ilişkin anlık duyurular |
| 📄 | `https://api.ibb.gov.tr/iett/AracAnaVeri/AracOzellik.asmx?wsdl` | Araç özellikleri, araç başına yakıt tüketimi |
| 📄 | `https://api.ibb.gov.tr/iett/ibb/ibb.asmx?wsdl` | Durak ve hat bilgileri (topluluk kaynaklarında `DurakDetay_GYY` gibi metotlar anılıyor) |
| 📄 | `https://api.ibb.gov.tr/iett/ibb/ibb360.asmx?wsdl` | Yolculuk ve sefer bilgileri |

Belge: [İETT Web Servis Kullanım Dokümanı v1.5](https://data.ibb.gov.tr/dataset/53b985b6-24af-4fda-aa59-1b45dde2e665/resource/6efd7520-0fbf-421b-975a-a73cb9137ef2/download/tr_iett-web-servis-kullanm-dokumanv.1.5.pdf)

⚠️ Mobiett uygulamasının kullandığı `ntcapi.iett.istanbul` JSON uçları **resmi dokümante değil**; topluluk projeleri (ör. `pcislocked/iett-middle`)
kullanıyor ve OAuth2 gerekebiliyor. Bu proje için kullanmıyoruz.

---

## 3. Metro İstanbul (REST/JSON)

Taban: `https://api.ibb.gov.tr/MetroIstanbul/api/MetroMobile/V2/` , yardım sayfası: `https://api.ibb.gov.tr/MetroIstanbul/Help`
(yardım sayfası bu oturumda 404 döndü). Yanıt biçimi: `{"Success":true,"Error":null,"Data":[...]}`.

| Durum | Metot | Ne işe yarar |
|---|---|---|
| ✅ | `GET .../GetServiceStatuses` | Hatların hizmet durumu: açıklama (arıza/kapalı mesajı), `IsActive`, `UpdateDate`, hat içeriği |
| 📄 | `GET .../GetLines` | Hat listesi |
| 📄 | `GET .../GetStations` | İstasyon bilgi listesi |
| 📄 | `GET .../GetStationById/{LineId}` | Hat Id'sine göre istasyonlar |
| 📄 | `GET .../GetRailwayGroups` | Raylı sistem grup listesi |
| 📄 | `GET .../GetDirections` | Hat yön bilgileri |
| 📄 | `GET .../GetDirectionById/{LineId}` | Hat Id'sine göre yön |
| 📄 | `GET .../GetDirectionsByLineIdAndStationId` | Hat ve istasyon Id'sine göre yön |
| 📄 | `GET .../GetStationBetweenTime` | İstasyonların başlangıç istasyonuna uzaklık süreleri |
| 📄 | `GET .../GetTimeTable` | Sefer tarifeleri |
| 📄 | `GET .../GetTicketPrice/TR` | Bilet fiyat listesi |
| 📄 | `GET .../GetFaultyEquipmentDetails` | Arızalı ekipman detayları |
| 📄 | `GET .../GetFaultyEquipments` | Arızalı ekipman ve teknik birim listesi |
| 📄 | `GET .../GetFailureTypes` | Arıza tipleri |
| 📄 | `GET .../GetFailuresTypes` | Arıza türleri (portalda ayrı kayıt) |
| 📄 | `GET .../GetTechnicalObjectTypes` | Teknik nesne türleri |
| 📄 | `GET .../GetAnnouncements/{Language}` | Duyurular (dil kodu parametresi) |
| 📄 | `GET .../GetNews/{Language}` | Haberler |
| 📄 | `GET .../GetActivities` | Etkinlikler |
| 📄 | `GET .../GetAddresses/{Language}` | Adresler |
| 📄 | `GET .../GetMaps` | Ağ haritası listesi |
| 📄 | `GET .../GetLineProjects` | Devam eden projeler |
| 📄 | `GET .../FrequentlyAskedQuestions` | Sıkça sorulan sorular |

Log gerçekçiliği için `GetFaultyEquipmentDetails` ve `GetServiceStatuses` iyi: gerçek arıza mesajı metinleri içeriyor.

> **2026-12-12 canlı doğrulama (loggen/generate_metro.py için):** ✅ `GetServiceStatuses` (yalnızca aktif aksamalı hatları döndürür, gerçek metinler), ✅ `GetLines` (18 hat), ✅ `GetStations` (248 istasyon, koordinat, asansör/yürüyen merdiven sayısı), ✅ `GetFaultyEquipments` (toplu ekipman sayıları), ✅ `GetFailureTypes`, ✅ `GetTicketPrice/TR`. ⚠️ `GetFaultyEquipmentDetails` düz GET ile **HTTP 405** verdi (parametre/POST gerekiyor olabilir, çözülmedi). Yanıtlar büyüktür (GetLines ~150 KB, GetStations ~70 KB); anlık görüntüler `loggen/data/metro_*.json`.

---

## 4. Trafik ve ulaşım yönetimi

| Durum | Adres | Ne işe yarar |
|---|---|---|
| ✅ | `GET https://api.ibb.gov.tr/tkmservices/api/TrafficData/v1/TrafficIndexHistory/{gün}/{periyot}` | İstanbul trafik indeksi geçmişi. Periyot: `Y` yıl, `M` ay, `D` gün, `H` saat, `5M` 5 dakika. Örn. `/1/H`. **XML döner**; `/1/5M` portalın örneği. Saatlik yük profilini gerçek veriyle kalibre etmek için ideal |
| 📄 | `https://api.ibb.gov.tr/tkmservices/Help/Api/GET-api-TrafficData-v1-TrafficIndexHistory-day-period` | Yukarıdakinin yardım sayfası (bu oturumda `uym.ibb.gov.tr`'a yönlendi) |
| ✅ | `GET https://api.ibb.gov.tr/web/api/junction` | Sinyalize kavşaklar: `JunctionNo`, ad, `XCoord` (boylam), `YCoord` (enlem). **2592 kayıt, ~276 KB**; anlık görüntü `loggen/data/traffic_junctions.json` (kullanıyor: `generate_traffic.py`) |
| ⚠️ | `GET https://api.ibb.gov.tr/teas/api/open_data` | Günlük yol bakım çalışmaları. **2026-12-12 denemesinde HTTP 404** (nginx); adres değişmiş olabilir, doğrulanamadı |

---

## 5. Çevre

| Durum | Adres | Ne işe yarar |
|---|---|---|
| ✅ | `GET https://api.ibb.gov.tr/havakalitesi/OpenDataPortalHandler/GetAQIStations` | Hava kalitesi istasyonları: `Id`, `Name`, `Adress`, `Location` (28 istasyon) |
| ✅ | `GET https://api.ibb.gov.tr/havakalitesi/OpenDataPortalHandler/GetAQIByStationId?StationId={Id}&StartDate=dd.MM.yyyy HH:mm:ss&EndDate=dd.MM.yyyy HH:mm:ss` | İstasyon saatlik ölçümü. **2026-12-12 canlı doğrulandı** (parametre adları ve tarih biçimi çalıştı). Yanıt: `[{"ReadTime","Concentration":{PM10,SO2,O3,NO2,CO},"AQI":{...,"AQIIndex","ContaminantParameter","State","Color"}}]`. CO tüm istasyonlarda `null`, bazı satırlarda `Concentration`/`AQI` tamamen `null`, Bağcılar'da neredeyse veri yok. Kullanıyor: `loggen/generate_environment.py` (anlık görüntü `loggen/data/air_quality.json`) |
| 📄 | `https://api.ibb.gov.tr/istac-zwr-toplam-yil-ws?wsdl` | İSTAÇ: aktarma istasyonlarında aylık karışık belediye atığı miktarı (SOAP) |

---

## 6. Diğer

| Durum | Adres | Ne işe yarar |
|---|---|---|
| ⚠️ 📄 | `https://halfiyatlaripublicdata.ibb.gov.tr/swagger/ui/index` | Hal ürünleri ve fiyatları (Swagger arayüzü). Swagger JSON'u bu oturumda boş yanıt verdi |
| 📄 | `https://api.ibb.gov.tr/cbsaltlik/arcgis/services/SolarHaritaWM/MapServer/WMSServer?request=GetCapabilities&service=WMS` | Solar enerji potansiyeli haritası (WMS). Ayrıca `SolarHaritaRenkliWM`, `SolarHaritaDiffuseWM` |
| 📄 | `https://api.ibb.gov.tr/cbsaltlik/arcgis/services/MAKS/YAPI_YOGUNLUK/MapServer/WMSServer?request=GetCapabilities&service=WMS` | Bina yoğunluk haritası (WMS) |
| ⚠️ | `https://sehirharitasiapi.ibb.gov.tr/` | İBB Şehir Haritası uygulaması: nöbetçi eczane, Wi-Fi noktaları, deprem toplanma alanları, çözüm noktaları katmanları. Bir web uygulaması; belgelenmiş REST uç noktası bulamadım. "Geliştiriciler için" bölümü var, incelenmedi |

---

## 7. Portalın kendi API'si (CKAN)

Taban: `https://data.ibb.gov.tr/api/3/action/`. Bu oturumda ✅ çalıştı. Portalda **577** veri seti var.
Veri seti biçimleri: XLSX 355, CSV 113, PDF 48, **API 41**, GeoJSON 37, XLS 9, XML 9, KML 5, OGC WMS 2.

| Metot | Örnek | Ne işe yarar |
|---|---|---|
| `package_search` | `.../package_search?fq=res_format:API&rows=100` | Veri seti arama; yukarıdaki 41 API kaydı buradan çıkarıldı |
| `package_show` | `.../package_show?id=ispark-otopark-listesi-web-servisi` | Veri seti ve kaynak adresleri |
| `package_list` | `.../package_list` | Tüm veri seti adları |
| `datastore_search` | `.../datastore_search?resource_id={id}&limit=100` | `datastore_active: true` olan CSV/XLSX kaynaklarda kayıt sorgusu. Hangi kaynakların aktif olduğunu kontrol etmedim |

Kurum bazlı sayılar (veri seti): Bilgi İşlem 95, Ulaşım 55, Metro İstanbul 37, Çevre Koruma 25, Raylı Sistem 25, İETT 12, İSPARK 10, **BELBİM 10**, İSKİ 18.

⚠️ **BELBİM (İstanbulkart) için canlı API yok.** 10 veri seti de dosya (CSV/XLSX) biçiminde. Bu yüzden İstanbulkart log
üreticisi gerçek bir API'ye dayanmayacak; toplu istatistik dosyaları kullanılabilir.

⚠️ **İSKİ baraj doluluğu için API yok.** Günlük doluluk dosya olarak yayımlanıyor:
`https://data.ibb.gov.tr/dataset/19c14482-14f2-4803-b4df-4cf4c6c42016/resource/b68cbdb0-9bf5-474c-91c4-9256c07c4bdf/download/dam_occupancy.csv`

### Ulaşımla ilgili GeoJSON dosyaları (doğrudan indirme)

`https://data.ibb.gov.tr/dataset/{dataset-id}/resource/{resource-id}/download/{dosya}` biçiminde. Tamamı için
`package_search?fq=res_format:GeoJSON&fl=name,title,res_url&rows=50` çağrılır. Örnekler:

| Veri seti | Dosya |
|---|---|
| İETT otobüs durakları | `iett-otobus-duraklar..geojson` |
| İETT hat güzergâhları | `iett-hat-guzergahlar-verisi.geojson` |
| Raylı sistem hatları / istasyonları / istasyon noktaları | `rayli_sistem_hat_verisi.geojson`, `rayli_sistem_istasyon_verisi.geojson`, `rayli_sistem_istasyon_poi_verisi.geojson` |
| Deniz ulaşım hatları / iskeleler | `deniz_ulasim_hat_verisi.geojson`, `deniz_iskele_verisi.geojson` |
| Taksi / dolmuş / minibüs hatları ve durakları | `istanbul_taksi*_*.geojson`, `istanbul_minibus_*.geojson` |
| Bisiklet yolları ve park alanları | `bisiklet_yollari.geojson`, `bisiklet_mikromobilite.geojson` |
| Elektrikli araç şarj istasyonları | `sarj_istasyonlari.geojson` |

---

## 8. Projede kullanım önerisi

| Uygulama (loggen) | Kullanılacak API |
|---|---|
| İSPARK | `ispark/Park` (kullanıyor), `ispark/ParkDetay` (tarife ve aylık ücret, ödeme tutarları için) |
| Mobiett / İETT | `GetHatOtoKonum`, `GetFiloAracKonum`, `Duyurular`, `HatDurakGuzergah` (hat kodları, durak adları) |
| İBB Çevre / Hava Kalitesi | `GetAQIStations`, `GetAQIByStationId` (kullanıyor: `loggen/generate_environment.py`) |
| Saatlik yük profili | `TrafficIndexHistory/{gün}/H` (gerçek gündüz/akşam zirvesi) |
| İBB Trafik Yönetimi (TKM) | `TrafficIndexHistory`, `web/api/junction` (kullanıyor: `loggen/generate_traffic.py`) |
| Metro İstanbul | `GetLines`, `GetStations`, `GetServiceStatuses`, `GetFaultyEquipments`, `GetTicketPrice` (kullanıyor: `loggen/generate_metro.py`) |
| İstanbul Senin, İstanbulkart, Beyaz Masa | Canlı API yok. Sentetik üretim; Çözüm Merkezi toplu istatistik dosyaları (2022) ve Şikayetvar örüntüleri referans |

## Kaynaklar

- [İBB Açık Veri Portalı, API formatlı veri setleri](https://data.ibb.gov.tr/dataset?res_format=API)
- [İBB Açık Veri Portalı CKAN API](https://data.ibb.gov.tr/api/3/action/package_search?fq=res_format:API&rows=100)
- [İETT Web Servis Kullanım Dokümanı v1.5](https://data.ibb.gov.tr/dataset/53b985b6-24af-4fda-aa59-1b45dde2e665/resource/6efd7520-0fbf-421b-975a-a73cb9137ef2/download/tr_iett-web-servis-kullanm-dokumanv.1.5.pdf)
- [İsbike istasyon durumları web servisi](https://data.ibb.gov.tr/dataset/isbike-stations-status-web-service/resource/e6880e52-2a7c-49e8-bfa4-a2e9876144c5)
- [İBB Şehir Haritası](https://sehirharitasiapi.ibb.gov.tr/)
- [İETT SOAP topluluk örneği (burakbayramli)](https://burakbayramli.github.io/dersblog/sk/2023/01/iett-ibb-otobus-verisi.html)
- [hakanatak/dataibbgovtr (İETT SOAP → GeoJSON)](https://github.com/hakanatak/dataibbgovtr)
- [pcislocked/iett-middle (Mobiett NTCAPI notları)](https://github.com/pcislocked/iett-middle)
