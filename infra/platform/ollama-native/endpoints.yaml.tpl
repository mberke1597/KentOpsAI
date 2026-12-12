# TEMPLATE, not applied as-is. scripts/ollama-native-fallback.ps1 -Enable replaces __HOST_IP__ with the Windows host
# address reachable from the Docker Desktop VM, writes a temp file and applies it. Endpoints for Service "ollama".
apiVersion: v1
kind: Endpoints
metadata:
  name: ollama
  namespace: kentops-ai
  labels:
    app.kubernetes.io/name: ollama
    app.kubernetes.io/part-of: kentops
subsets:
  - addresses:
      - ip: __HOST_IP__
    ports:
      - name: http
        port: 11434
        protocol: TCP
