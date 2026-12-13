# infra/observability

**Sahip:** Berke

**Amaç:** Gözlemlenebilirlik yapılandırması: Helm values, Prometheus rule'ları, Alertmanager config ve Grafana dashboard JSON dosyaları.

## Operations (English)

Installed by the `obs` step: `infra/scripts/steps/30-obs.ps1` (`-RunSmoke` also runs the smoke test). Do not apply by hand
unless debugging. Versions are pinned in `infra/helm-versions.yaml`.

### Layout
- `values/otel-collector.yaml`, `values/prometheus.yaml`, `values/loki.yaml`, `values/grafana.yaml`: Helm values.
- `rules/kentops.rules.yml`: readable source of the alerting rules. **Keep it identical to**
  `serverFiles."alerting_rules.yml".groups` in `values/prometheus.yaml` (the chart embeds the rules through values; there is no
  file-based include). After editing the rules file, copy the `groups:` block into the values file, then check with
  `helm template` (below).
- `rules/demo-city.rules.yaml`: odeme-api alerts (group `demo-city`), mirrored as a second group in `values/prometheus.yaml` the same way.
- The same group also holds the generic `loggen` alerts `ServiceHighErrorRate` and `ServiceLatencyHigh` (all `kentops_synthetic` services).
- Log-based alert `TrafficIndexStale` (stale data while the API still returns 200) is a Loki ruler rule in `values/loki.yaml`.
- `dashboards/kentops-infra.json` ("KentOps - Altyapi", uid `kentops-infra`) and `dashboards/kustomization.yaml`, which turns it into
  a ConfigMap labelled `grafana_dashboard=1`. The kustomization sits next to the JSON because kustomize refuses files outside its root.
- `extras/`: dashboards, `gpu-exporter/` (Deployment + Service), `networkpolicy.yaml`.
- `extras/smoke/`: telemetrygen job and verifier job. Not part of `extras/`; applied only with `-RunSmoke`.

### Service names (verified with `helm template`)
`prometheus:9090`, `alertmanager:9093`, `loki:3100`, `otel-collector:4317/4318`, `grafana:3000`. The Grafana chart has no
`fullnameOverride`; its Service is named after the release, so the release is called `grafana`.

### Validate offline (no cluster)
```
helm template prometheus prometheus --repo https://prometheus-community.github.io/helm-charts --version 31.2.0 -n observability -f infra/observability/values/prometheus.yaml --kube-version 1.34.0 | kubeconform -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
kubectl kustomize infra/observability/extras | kubeconform -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
kubectl kustomize infra/observability/extras/smoke | kubeconform -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
```
The same pattern works for the other three charts (`opentelemetry-collector`, `loki`, `grafana`). Versions: see `infra/helm-versions.yaml`.

### Configurable
- Retention and scrape: `prometheus.yaml` (`server.retention`, `server.global.*`), `loki.yaml` (`limits_config.retention_period`).
- Alert routing: `alertmanager.config` in `prometheus.yaml`. The receiver URL is the BFF endpoint and returns 404 until the BFF exists.
- Loki index labels: `loki.yaml`, `limits_config.otlp_config.resource_attributes`. The indexed set is `service.name`,
  `service.namespace`, `kentops.team` (Loki stores them as `service_name`, `service_namespace`, `kentops_team`).
  Severity is intentionally not configured here; see the caveat below.
- Dashboard: edit the JSON, then re-apply `extras/` (the sidecar reloads it).
- Grafana admin: Secret `grafana-admin` (created once by the step script; `admin-user` is `admin`).

### Known caveats
- **Loki `level` label.** plan.md section 5.1 lists `level` as an index label. Loki 3.x maps OTLP severity to `detected_level`
  and does not index it by default. Making `level` an index label needs either a collector transform that copies severity into a
  resource or log attribute, or a Loki config key this chart did not confirm. Not done in Phase 1d; decide with the logs owner.
- **`otlp_config` keys** (`ignore_defaults`, `attributes_config`) are written from Loki 3.x documentation knowledge. `helm show values`
  does not document them, so they are not validated by the chart. Check against Loki logs after the first install.
- **gpu-exporter (WSL recipe).** Privileged, with `/usr/lib/wsl/*` and `/dev/dxg` hostPaths. The container may not contain the
  glibc loader that WSL's `nvidia-smi` needs; if so the pod runs but scrapes fail. The `/dev/dxg` CharDevice mount fails the pod on
  a machine without WSL. Fallback, if the recipe does not work: run `nvidia_gpu_exporter` natively on Windows on port 9835 and
  replace the Deployment with a selector-less Service `gpu-exporter` plus an `Endpoints` object pointing at the host IP.
  Prometheus scrapes the same way.
- **Grafana chart is marked deprecated upstream** (`helm` prints a warning). It is kept because it is the pinned chart.
- **NetworkPolicies are not enforced** on this Docker Desktop setup (no CNI). They are written and validated, not tested.
- **Prometheus scrapes node-exporter with hostNetwork**, so pod NetworkPolicies do not apply to it. `hostRootFsMount` is disabled
  on purpose (Docker Desktop node).
- **Smoke jobs are immutable.** The step script deletes them before re-applying.

### Memory budget (limits, sum of all containers of this stack)
| Workload | Limit |
|---|---|
| otel-collector | 256 Mi |
| prometheus server + configmap-reload | 768 Mi + 32 Mi |
| kube-state-metrics | 64 Mi |
| node-exporter (per node) | 64 Mi |
| alertmanager + configmap-reload | 128 Mi + 32 Mi |
| loki | 512 Mi |
| grafana + sidecar | 256 Mi + 96 Mi |
| gpu-exporter | 64 Mi |
| **Total** | **2272 Mi (about 2.2 GiB), under the 2.5 GiB budget** |

The smoke jobs add about 160 Mi limit while they run.
