# platform/web

Owner: Berke. The React executive and operator UI (`web/`) served by nginx-unprivileged in namespace `kentops`.

## Layout

- `kustomization.yaml`: namespace `kentops`, lists the resources below. No overlays.
- `deployment.yaml`: Deployment `web`, image `kentops/web:dev` (`IfNotPresent`, built locally from `web/Dockerfile`),
  1 replica, container port 8080 (named `http`), readiness and liveness on `/`, requests 10m CPU / 16Mi memory,
  limits 200m / 64Mi. Restricted securityContext: non-root uid 101, RuntimeDefault seccomp, no privilege escalation,
  read-only root filesystem (emptyDir for `/var/cache/nginx` and `/tmp`), all capabilities dropped.
- `service.yaml`: ClusterIP `web`, port 80 -> 8080. Client endpoint `web.kentops.svc:80`.
- `ingress.yaml`: Ingress `web`, host `kentops.localhost`, path `/` (Prefix), class `nginx`.
  It does not claim `/bff`; the `bff` Ingress (BFF branch) routes that path on the same host.
- `networkpolicy.yaml`: ingress to the web pods on 8080 only from namespace `ingress-nginx`.

No secrets and no environment variables: the build has no runtime configuration. The BFF is reached through the
ingress, so nginx has no upstream.

## Build and apply

```powershell
docker build -t kentops/web:dev web                                # build context is web/
kubectl kustomize infra/platform/web | kubeconform -strict -ignore-missing-schemas -summary
kubectl --context docker-desktop apply -k infra/platform/web       # normally applied by the infra scripts
kubectl --context docker-desktop -n kentops rollout status deploy/web
```

Open `http://kentops.localhost/` once the BFF Ingress is applied too, so that the list and SignalR work.

## Notes

- The image is built locally (single-node Docker Desktop cluster, no registry), so `imagePullPolicy: IfNotPresent`.
- NetworkPolicy is not enforced on Docker Desktop (no CNI). The policy is written for a real cluster.
- nginx config lives in `web/nginx.conf`: SPA fallback, gzip, long cache for `/assets/`, `index.html` revalidated.
