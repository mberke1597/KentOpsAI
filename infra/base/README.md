# infra/base

**Sahip:** Berke

**Amaç:** Kustomize tabanı: 6 namespace, her namespace'te `default-deny-all` ve `allow-dns` NetworkPolicy'leri. ingress-nginx burada değil; Helm ile `steps/10-base.ps1` kurar.

## İçerik

| Yol | Ne |
| --- | --- |
| `kustomization.yaml` | Tabanın giriş noktası |
| `namespaces.yaml` | `kentops` (app), `kentops-ai` (ai), `data` (data), `observability` (obs), `demo-city` (city), `gitops` (gitops) |
| `network-policies/<ns>.yaml` | Her namespace için iki policy: `default-deny-all` (Ingress+Egress, kuralsız) ve `allow-dns` (kube-system `k8s-app=kube-dns`, UDP+TCP 53). 12 nesne |
| `ingress-nginx/values.yaml` | ingress-nginx chart 4.15.1 değerleri (Helm ile kurulur, Kustomize'a girmez) |

Her namespace `kentops.io/zone=<zone>` ve `app.kubernetes.io/part-of=kentops` etiketlerini taşır. NetworkPolicy peer'ları `kubernetes.io/metadata.name` etiketiyle namespace seçer.

Namespace nesneleri yalnızca bu taban tarafından oluşturulur. Diğer dallar Namespace eklemez; kendi workload'larına gereken ek NetworkPolicy izinlerini ekler.

## Uygulama

Doğrudan uygulamak yerine `steps/10-base.ps1` (ya da `bootstrap.ps1 -Only base`) kullanın. Adım `kubectl apply -k infra/base` çalıştırır, ardından Helm ile ingress-nginx'i kurar.

## Yalnızca render ve doğrulama (küme gerektirmez)

```powershell
kubectl kustomize infra/base | C:\Users\berke\.kentops-tools\kc\kubeconform.exe -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -

helm template ingress-nginx ingress-nginx --repo https://kubernetes.github.io/ingress-nginx --version 4.15.1 -n ingress-nginx -f infra/base/ingress-nginx/values.yaml --kube-version 1.34.0 | C:\Users\berke\.kentops-tools\kc\kubeconform.exe -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
```

Beklenen sonuç: 18 nesne (6 Namespace, 12 NetworkPolicy), hata yok.

## Yapılandırılabilir noktalar

- ingress-nginx sürümü: `infra/helm-versions.yaml`.
- ingress-nginx değerleri: `ingress-nginx/values.yaml` (1 replika, LoadBalancer, varsayılan IngressClass, admission webhook kapalı, snippet annotation kapalı, metrik açık, ServiceMonitor kapalı). Hostlar `*.localhost`.
- Ek izinler (örn. ingress-nginx'ten gelen trafik, Ollama'ya erişim) bu tabana değil, ilgili bileşenin dizinine eklenir.

## Bilinen kısıt

Kümede CNI yoktur. NetworkPolicy'ler yazılır ve geçerlidir ama Docker Desktop'ta uygulanmayabilir. Durumu `scripts/netpol-test.ps1` ile kontrol edin.
