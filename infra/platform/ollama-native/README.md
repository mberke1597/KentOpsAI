# platform/ollama-native

Fallback (plan 1b): Ollama runs on the Windows host and the cluster reaches it through a Service without selector plus a
manual Endpoints object. Owner: Berke.

## Files

- `service.yaml`: Service `ollama` (kentops-ai) without selector. Same name as the in-cluster Service, so **only one mode
  can be applied at a time**. Applying it replaces `platform/ollama/base/service.yaml`.
- `endpoints.yaml.tpl`: template with `__HOST_IP__`. Not applied as-is.
- `endpoints.example.yaml`: rendered example with 192.0.2.10 (documentation address). Used for validation.
- `networkpolicy.yaml`: template with `__HOST_CIDR__`. Lets model-gateway (namespace `kentops`) reach the host on TCP 11434.

## Use

```powershell
.\infra\scripts\ollama-native-fallback.ps1 -Status
.\infra\scripts\ollama-native-fallback.ps1 -Enable            # prints the manual steps; renders and applies the objects
.\infra\scripts\ollama-native-fallback.ps1 -Disable           # restores the in-cluster Service
```

`-Enable` never changes Windows environment variables. You set `OLLAMA_HOST=0.0.0.0:11434` yourself and restart Ollama.
The firewall rule is printed. It is applied only with `-ApplyFirewall` in an elevated session.

The host address defaults to the one `host.docker.internal` resolves to on Windows, otherwise 192.168.65.254 (Docker Desktop
host gateway). Pass `-HostIp` to override. **Verify the address from a pod** before relying on it.

## Validate offline

```powershell
# No kustomization here: validate the files directly.
kubeconform.exe -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 infra/platform/ollama-native/service.yaml infra/platform/ollama-native/endpoints.example.yaml
```

The NetworkPolicy is not enforced on Docker Desktop (spike S2).
