# NetworkPolicy check: runs an allowed and a forbidden request against a test server and reports whether
# policies are enforced. Creates the temporary namespace netpol-test and always deletes it at the end.
# Usage:
#   .\infra\scripts\netpol-test.ps1                   # report only; WARN when not enforced
#   .\infra\scripts\netpol-test.ps1 -ExpectEnforced   # exit 1 when policies are not enforced
# Exit codes: 0 = enforced, or not enforced without -ExpectEnforced; 1 = not enforced with -ExpectEnforced,
# or the allowed path is blocked, or the test could not run.
param([switch]$ExpectEnforced)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\steps\00-common.ps1"

$ns = 'netpol-test'
$manifest = [System.IO.Path]::GetTempFileName()

$manifestYaml = @'
apiVersion: v1
kind: Namespace
metadata:
  name: netpol-test
  labels:
    kentops.io/temp: "true"
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: netpol-server
  namespace: netpol-test
  labels:
    app.kubernetes.io/name: netpol-server
    app.kubernetes.io/part-of: kentops
spec:
  replicas: 1
  selector:
    matchLabels:
      app.kubernetes.io/name: netpol-server
  template:
    metadata:
      labels:
        app.kubernetes.io/name: netpol-server
        app.kubernetes.io/part-of: kentops
    spec:
      containers:
        - name: nginx
          image: nginx:1.27-alpine
          ports:
            - containerPort: 80
          resources:
            requests: {cpu: 10m, memory: 16Mi}
            limits: {cpu: 200m, memory: 64Mi}
---
apiVersion: v1
kind: Service
metadata:
  name: netpol-server
  namespace: netpol-test
  labels:
    app.kubernetes.io/name: netpol-server
    app.kubernetes.io/part-of: kentops
spec:
  selector:
    app.kubernetes.io/name: netpol-server
  ports:
    - port: 80
      targetPort: 80
---
apiVersion: v1
kind: Pod
metadata:
  name: netpol-client-allowed
  namespace: netpol-test
  labels:
    app.kubernetes.io/name: netpol-client-allowed
    app.kubernetes.io/part-of: kentops
spec:
  containers:
    - name: busybox
      image: busybox:1.36
      command: ["sleep", "3600"]
      resources:
        requests: {cpu: 10m, memory: 8Mi}
        limits: {cpu: 100m, memory: 32Mi}
---
apiVersion: v1
kind: Pod
metadata:
  name: netpol-client-forbidden
  namespace: netpol-test
  labels:
    app.kubernetes.io/name: netpol-client-forbidden
    app.kubernetes.io/part-of: kentops
spec:
  containers:
    - name: busybox
      image: busybox:1.36
      command: ["sleep", "3600"]
      resources:
        requests: {cpu: 10m, memory: 8Mi}
        limits: {cpu: 100m, memory: 32Mi}
---
# Default deny: no ingress to any pod in netpol-test unless an allow policy matches.
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: netpol-default-deny
  namespace: netpol-test
spec:
  podSelector: {}
  policyTypes: [Ingress]
---
# Explicit allow: only netpol-client-allowed may reach netpol-server on TCP 80.
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: netpol-allow-allowed-client
  namespace: netpol-test
spec:
  podSelector:
    matchLabels:
      app.kubernetes.io/name: netpol-server
  policyTypes: [Ingress]
  ingress:
    - from:
        - podSelector:
            matchLabels:
              app.kubernetes.io/name: netpol-client-allowed
      ports:
        - protocol: TCP
          port: 80
'@

function Invoke-Probe {
    # Runs wget from a client pod against the server. Returns the exit code (0 = request succeeded).
    param([Parameter(Mandatory)][string]$Pod)
    $r = Invoke-NativeCapture -Exe 'kubectl' -Arguments @(
        '--context', $script:Ctx, 'exec', $Pod, '-n', $ns, '--',
        'wget', '-T', '5', '-q', '-O', '-', 'http://netpol-server/'
    )
    return $r.ExitCode
}

$code = 1
try {
    Write-Step "netpol-test: start (ExpectEnforced=$([bool]$ExpectEnforced))"
    Assert-Context

    # Remove leftovers from an earlier run, then create the fresh test namespace and workloads.
    Invoke-Kubectl @('delete', 'namespace', $ns, '--ignore-not-found', '--wait=true', '--timeout=120s') | Out-Null
    Set-Content -LiteralPath $manifest -Value $manifestYaml -Encoding ASCII
    Invoke-Kubectl @('apply', '-f', $manifest) | ForEach-Object { Write-Host ("    " + $_) }

    Wait-Rollout -Namespace $ns -Kind deployment -Name 'netpol-server' -TimeoutSec 120
    Invoke-Kubectl @('wait', '--for=condition=Ready', 'pod/netpol-client-allowed', 'pod/netpol-client-forbidden',
        '-n', $ns, '--timeout=120s') | Out-Null

    Write-Step 'netpol-test: probes (wget -T 5)'
    $allowedExit = Invoke-Probe -Pod 'netpol-client-allowed'
    $forbiddenExit = Invoke-Probe -Pod 'netpol-client-forbidden'
    Write-Info "allowed client (explicit allow policy):  exit $allowedExit (0 = request reached the server)"
    Write-Info "forbidden client (no allow policy):      exit $forbiddenExit (non-zero = blocked)"

    Write-Step 'netpol-test: result'
    if ($allowedExit -ne 0) {
        Write-Host '[FAIL] the allowed path is blocked. The explicit allow policy does not work; investigate before trusting any policy.' -ForegroundColor Red
        $code = 1
    }
    elseif ($forbiddenExit -ne 0) {
        Write-Host '[PASS] ENFORCED: the allowed path works and the forbidden path is blocked.' -ForegroundColor Green
        $code = 0
    }
    else {
        Write-Host '[WARN] NOT ENFORCED (known on Docker Desktop, see docs/spikes/phase1-spikes.md). The forbidden path was not blocked.' -ForegroundColor Yellow
        if ($ExpectEnforced) {
            Write-Host '       -ExpectEnforced was given: failing.' -ForegroundColor Red
            $code = 1
        }
        else {
            $code = 0
        }
    }
}
catch {
    Write-Host ("netpol-test error: " + $_.Exception.Message) -ForegroundColor Red
    $code = 1
}
finally {
    Write-Step 'netpol-test: cleanup'
    try {
        Invoke-Kubectl @('delete', 'namespace', $ns, '--ignore-not-found', '--wait=true', '--timeout=120s') | Out-Null
        Write-Info "namespace $ns deleted"
    }
    catch {
        Write-Warning "could not delete namespace ${ns}: $($_.Exception.Message)"
    }
    Remove-Item -LiteralPath $manifest -ErrorAction SilentlyContinue
}

exit $code
