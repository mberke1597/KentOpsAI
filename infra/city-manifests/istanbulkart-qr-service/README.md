# istanbulkart-qr-service (release anchor)

**Sahip:** istanbulkart takımı (Argo CD uygulaması: `infra/gitops/apps/istanbulkart-qr-service.yaml`)

## Amaç

ADR-0005 (İstanbulkart D demo, senaryo D). loggen, simüle edilen `istanbulkart-qr-service` için sürüm bilgisini
bu servisin `GET /version` cevabından okur. Git'te hangi sürüm yazıyorsa, cluster'da o sürüm görünür. Bir takım
fix PR'ı yalnızca `kustomization.yaml` içindeki `newTag` alanını değiştirerek sürümü geri alabilir.

## Önemli: Çapa pod'u gerçek qr-service değildir

- Gerçek bir QR servisi değildir. Telemetri göndermez, OTel endpoint'i yoktur, veri yazmaz.
- Görüntü loggen imajıdır (`kentops/loggen:dev`), `60-loggen.ps1` tarafından `1.8.6` ve `1.9.0` etiketleriyle yeniden etiketlenir.
  İki etiket aynı derlemedir.
- Pod, stdlib Python HTTP sunucusu çalıştırır: `/healthz` ve `/version`. `APP_VERSION` ortam değişkeni, kustomize
  `replacements` ile imaj etiketinden doldurulur.

## Kaynaklar

| Dosya | İçerik |
|---|---|
| `deployment.yaml` | Tek replika, `Recreate` stratejisi, SIGTERM işleyicisi, `terminationGracePeriodSeconds: 5` |
| `service.yaml` | ClusterIP, port 8080 |
| `networkpolicy.yaml` | Yalnızca `app.kubernetes.io/name: loggen` etiketli pod'lar 8080'e erişebilir. Egress politikası yok |
| `kustomization.yaml` | `images` (`newTag`) ve `replacements` (APP_VERSION) |

## Çevrimdışı doğrulama

```
kubectl kustomize infra/city-manifests/istanbulkart-qr-service | kubeconform -strict -ignore-missing-schemas -summary
```

## Yerel imaj etiketleri

`infra/scripts/steps/60-loggen.ps1` şu iki etiketi oluşturur:

```
docker tag kentops/loggen:dev kentops/istanbulkart-qr-service:1.8.6
docker tag kentops/loggen:dev kentops/istanbulkart-qr-service:1.9.0
```

`kentops/loggen:dev` yoksa script hata verir. Bu durumda `60-loggen.ps1` parametresiz çalıştırılmalıdır (build dahil).

## Mevcut bir kurulumu güncelleme

Bu dizin, ilk seed'den sonra eklenmiştir. Mevcut kurulumlarda `gitea-seed.ps1` yalnızca "boş repo" durumunda dosya
gönderiyordu. Bu nedenle aşağıdaki adımlar gerekir:

1. `.\infra\scripts\steps\60-loggen.ps1 -SkipBuild` (yalnızca etiketler; imaj zaten var olmalı)
2. `.\infra\scripts\gitea-seed.ps1 -Reseed` (`ibb/city-manifests` içinde olmayan dosyaları ekler, mevcut dosyalara dokunmaz)
3. `kubectl --context docker-desktop apply -k infra/gitops/apps` (Argo CD Application'ı oluşturur)
