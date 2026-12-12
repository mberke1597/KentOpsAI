# Konum verisi (GeoJSON)

Bu dosyalar MSW mock'larında ve gerçek BFF'te (`GET /bff/map/features`) kullanılır: BFF imajı bu dizini `/app/geo` olarak kopyalar (`services/bff/Dockerfile`) ve durumu servislerden ekler.
Koordinatlar `loggen/data/*.json` dosyalarındaki gerçek İBB açık veri çekimlerinden alınmıştır (uydurma koordinat yoktur).
Lisans: İBB Açık Veri Lisansı. Koordinatlar 5 ondalığa yuvarlanmıştır.

| Dosya | Kaynak | Adet |
|---|---|---|
| `ispark-parks.json` | İSPARK otopark listesi (`loggen/data/ispark_parks.json`, İBB açık veri) | 234 |
| `metro-stations.json` | Metro İstanbul API GetStations (`loggen/data/metro_stations.json`) | 248 |
| `metro-lines.json` | Aynı istasyonlar, hat sırasına göre bağlanmış çizgi (türetilmiş, yaklaşık güzergâh) | 18 |
| `traffic-junctions.json` | İBB sinyalize kavşaklar (`loggen/data/traffic_junctions.json`) | 2592 |

Çevre (hava kalitesi) istasyonlarının koordinatı vardır (`loggen/data/air_quality.json`) ancak çevre uygulaması
panelde henüz bir uygulama olarak yer almadığından haritaya eklenmedi.
