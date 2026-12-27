# Local Kubernetes only: Rancher Desktop or Minikube.
#   scripts\k8s.ps1 deploy -Context rancher-desktop -Engine docker|nerdctl [-Tag TAG] [-SkipBuild]
#   scripts\k8s.ps1 deploy -Context minikube        -Engine minikube       [-Tag TAG] [-SkipBuild]
#   scripts\k8s.ps1 smoke|status|logs|password|forward|stop -Context CONTEXT [-Port 8080]
#   scripts\k8s.ps1 observability|grafana-password -Context CONTEXT   (optional stack, see docs/observability.md)
#   scripts\k8s.ps1 grafana -Context CONTEXT [-Port 3000]
#   scripts\k8s.ps1 reset  -Context CONTEXT -ConfirmNamespace logistics-demo     (DELETES the database)
param(
    [Parameter(Mandatory)][ValidateSet('deploy', 'smoke', 'status', 'logs', 'password', 'forward', 'stop', 'reset',
        'observability', 'grafana', 'grafana-password')]
    [string]$Command,
    [string]$Context,
    [ValidateSet('docker', 'nerdctl', 'minikube')][string]$Engine,
    [string]$Tag,
    [int]$Port,
    [string]$ConfirmNamespace,
    [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'
if (-not $Port) { $Port = if ($Command -eq 'grafana') { 3000 } else { 8080 } }
Set-Location (Join-Path $PSScriptRoot '..')
$ns = 'logistics-demo'
function Assert-Success { if ($LASTEXITCODE -ne 0) { throw "The last command failed with exit code $LASTEXITCODE." } }

# Safety: the context is always explicit, has a known local name, and points to a loopback or private address.
if (-not $Context) { throw '-Context is required. The current kubectl context is never used.' }
if ($Context -cnotmatch '^(rancher-desktop|minikube|minikube-.+)$') {
    throw "Context '$Context' is not a known local context (rancher-desktop, minikube, minikube-*)."
}
$server = kubectl --context $Context config view --minify -o 'jsonpath={.clusters[0].cluster.server}'; Assert-Success
$apiHost = ([Uri]$server).Host
if ($apiHost -notmatch '^(localhost|127\.[0-9.]+|10\.[0-9.]+|192\.168\.[0-9.]+|172\.(1[6-9]|2[0-9]|3[01])\.[0-9.]+)$') {
    throw "API server '$apiHost' is not a local address."
}
$k = '--context', $Context
$kn = '--context', $Context, '-n', $ns

function Get-Manifest([string]$Folder) {
    $yaml = kubectl kustomize "deploy/k8s/base/$Folder"; Assert-Success
    $yaml -replace 'logistics-tender-demo:local', $image -replace 'name: db-migrate$', "name: db-migrate-$Tag"
}

function New-Password {
    $bytes = New-Object byte[] 16
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

function Build-Image {
    $runtime = kubectl @k get nodes -o 'jsonpath={.items[0].status.nodeInfo.containerRuntimeVersion}'; Assert-Success
    switch ($Engine) {
        'docker' {
            if ($Context -ne 'rancher-desktop' -or $runtime -notlike 'docker://*') {
                throw "-Engine docker needs Rancher Desktop with the dockerd (moby) engine. This node uses $runtime."
            }
            if (-not $SkipBuild) { docker build -t $image .; Assert-Success }
            docker image inspect $image --format 'Image in cluster engine: {{.Id}}'; Assert-Success
        }
        'nerdctl' {
            if ($Context -ne 'rancher-desktop' -or $runtime -notlike 'containerd://*') {
                throw "-Engine nerdctl needs Rancher Desktop with the containerd engine. This node uses $runtime."
            }
            if (-not $SkipBuild) { nerdctl --namespace k8s.io build -t $image .; Assert-Success }
            nerdctl --namespace k8s.io image inspect $image --format 'Image in cluster engine: {{.Id}}'; Assert-Success
        }
        'minikube' {
            if ($Context -notlike 'minikube*') { throw '-Engine minikube needs a Minikube context.' }
            if (-not $SkipBuild) {
                docker build -t $image .; Assert-Success
                # Through a file: "image load NAME" of some Minikube versions fails on Windows because it needs wmic.
                $archive = ".image-$Tag.tar"
                try {
                    docker save -o $archive $image; Assert-Success
                    minikube --profile $Context image load $archive; Assert-Success
                }
                finally { Remove-Item $archive -ErrorAction SilentlyContinue }
            }
            $found = minikube --profile $Context image ls | Where-Object { $_ -like "*$image*" }
            if (-not $found) { throw 'The image is not in the Minikube node.' }
            $found
        }
    }
}

function Initialize-Secret {
    if (kubectl @kn get secret app-secrets --ignore-not-found -o name) {
        Write-Host 'Secret app-secrets already exists. Kept.'; return
    }
    Assert-Success
    if (kubectl @kn get pvc -o name) {
        throw 'A database volume exists but its Secret is gone. Restore the Secret, or use reset (deletes all data).'
    }
    $dbPassword = New-Password
    # Through stdin, so that the values are not visible in the process list. "create" does not store a copy
    # in an annotation, which "apply" would do.
    @"
apiVersion: v1
kind: Secret
metadata:
  name: app-secrets
stringData:
  POSTGRES_PASSWORD: "$dbPassword"
  ConnectionStrings__Default: "Host=db;Port=5432;Database=logistics;Username=logistics;Password=$dbPassword"
  DemoAuth__Password: "$(New-Password)"
"@ | kubectl @kn create -f -
    Assert-Success
}

function Get-JobState([string]$Job) {
    $status = kubectl @kn get job $Job --ignore-not-found -o json; Assert-Success
    if ($status) { ($status | Out-String | ConvertFrom-Json).status.conditions | Where-Object status -eq 'True' | ForEach-Object type }
}

function Invoke-Migration {
    $job = "db-migrate-$Tag"
    # A failed Job of the same version is replaced.
    if ((Get-JobState $job) -contains 'Failed') { kubectl @kn delete job $job --wait; Assert-Success }
    Get-Manifest 'migrate' | kubectl @k apply -f -; Assert-Success
    foreach ($attempt in 1..100) {
        $state = @(Get-JobState $job)
        if ($state -contains 'Complete') {
            kubectl @kn logs "job/$job" --tail=20
            Write-Host 'Migration finished.'; return
        }
        if ($state -contains 'Failed') { break }
        Start-Sleep -Seconds 2
    }
    kubectl @kn describe job $job | Select-Object -Last 15 | Write-Host
    kubectl @kn logs -l "job-name=$job" --tail=50 | Write-Host
    throw 'The migration did not finish. The web app was NOT deployed.'
}

function Invoke-Smoke {
    $output = kubectl @kn exec deployment/web -- dotnet LogisticsTenderDemo.dll smoke
    $output | Write-Host
    Assert-Success
    $contract = ($output | Where-Object { $_ -match '^SMOKE_CONTRACT_ID=' }) -replace '^SMOKE_CONTRACT_ID=', ''

    Write-Host 'Restarting db and web ...'
    kubectl @kn rollout restart statefulset/db; Assert-Success
    kubectl @kn rollout status statefulset/db --timeout=240s; Assert-Success
    kubectl @kn rollout restart deployment/web; Assert-Success
    kubectl @kn rollout status deployment/web --timeout=180s; Assert-Success
    kubectl @kn exec deployment/web -- dotnet LogisticsTenderDemo.dll smoke --verify-contract $contract; Assert-Success

    $arguments = "--context $Context -n $ns port-forward --address 127.0.0.1 svc/web ${Port}:8080"
    $forward = Start-Process kubectl -ArgumentList $arguments -PassThru -WindowStyle Hidden
    try {
        Start-Sleep -Seconds 3
        if ($forward.HasExited) { throw "Port-forward stopped. Port $Port is probably in use. Try -Port." }
        $ready = try { (Invoke-WebRequest "http://127.0.0.1:$Port/health/ready" -UseBasicParsing -TimeoutSec 15).Content } catch { '' }
        if ($ready -ne 'Healthy') { throw "Port $Port is not answered by this app. Try another one with -Port." }
        Write-Host "$ready from the host through port-forward"
    }
    finally {
        # /T: Rancher Desktop's kubectl is a launcher. Killing only the launcher would leave the port open.
        if (-not $forward.HasExited) { taskkill /T /F /PID $forward.Id | Out-Null }
    }
    Write-Host 'KUBERNETES SMOKE PASSED'
}

function Install-Observability {
    kubectl @kn get deployment web -o name *> $null
    if ($LASTEXITCODE -ne 0) { throw "Deploy the app first: scripts\k8s.ps1 deploy -Context $Context ..." }
    if (kubectl @kn get secret grafana-admin --ignore-not-found -o name) {
        Write-Host 'Secret grafana-admin already exists. Kept.'
    }
    else {
        @"
apiVersion: v1
kind: Secret
metadata:
  name: grafana-admin
stringData:
  password: "$(New-Password)"
"@ | kubectl @kn create -f -
        Assert-Success
    }
    kubectl @k apply -k deploy/observability; Assert-Success
    foreach ($name in 'otel-collector', 'prometheus', 'jaeger', 'loki', 'grafana') {
        kubectl @kn rollout status "deployment/$name" --timeout=240s; Assert-Success
    }
    # Kept by later "deploy" runs: kubectl apply removes only fields that an earlier apply had set.
    kubectl @kn set env deployment/web OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317 `
        OTEL_SERVICE_NAME=logistics-tender-demo OTEL_METRIC_EXPORT_INTERVAL=10000
    Assert-Success
    kubectl @kn rollout status deployment/web --timeout=180s; Assert-Success
    Write-Host "Observability stack running. Next: scripts\k8s.ps1 grafana -Context $Context"
}

switch ($Command) {
    'deploy' {
        if (-not $Engine) { throw '-Engine docker, nerdctl or minikube is required.' }
        if ($SkipBuild -and -not $Tag) { throw '-SkipBuild needs -Tag.' }
        if (-not $Tag) { $Tag = "local-$(Get-Date -Format yyyyMMddHHmmss)" }
        if ($Tag -cnotmatch '^[a-z0-9]([a-z0-9-]{0,38}[a-z0-9])?$') { throw "The tag may contain only a-z, 0-9 and '-' (max. 40)." }
        $image = "logistics-tender-demo:$Tag"
        Write-Host "Context:   $Context ($server)`nNamespace: $ns`nEngine:    $Engine`nImage:     $image"

        Build-Image
        kubectl @k apply -f deploy/k8s/base/infra/namespace.yaml; Assert-Success
        Initialize-Secret
        Get-Manifest 'infra' | kubectl @k apply -f -; Assert-Success
        kubectl @kn rollout status statefulset/db --timeout=240s; Assert-Success
        Invoke-Migration
        Get-Manifest 'web' | kubectl @k apply -f -; Assert-Success
        kubectl @kn rollout status deployment/web --timeout=180s; Assert-Success
        Write-Host "Deployed. Next: scripts\k8s.ps1 forward -Context $Context"
    }
    'smoke' { Invoke-Smoke }
    'status' { kubectl @kn get 'pods,svc,pvc,jobs' -o wide }
    'logs' { kubectl @kn logs deployment/web --tail=100 }
    'observability' { Install-Observability }
    'grafana-password' {
        $value = kubectl @kn get secret grafana-admin -o 'jsonpath={.data.password}'; Assert-Success
        [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($value))
    }
    'grafana' {
        Write-Host "Grafana: http://localhost:$Port (Ctrl+C stops it). Prometheus and Jaeger: kubectl port-forward svc/prometheus 9090 or svc/jaeger 16686"
        kubectl @kn port-forward --address 127.0.0.1 svc/grafana "${Port}:3000"
    }
    'password' {
        $value = kubectl @kn get secret app-secrets -o 'jsonpath={.data.DemoAuth__Password}'; Assert-Success
        [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($value))
    }
    'forward' {
        Write-Host "http://localhost:$Port (Ctrl+C stops it)"
        # kubectl ends port-forward when a browser drops a connection abruptly or the pod is replaced. Reconnect
        # then, but give up if it fails immediately (port in use, no pod).
        while ($true) {
            $started = Get-Date
            kubectl @kn port-forward --address 127.0.0.1 svc/web "${Port}:8080"
            if (((Get-Date) - $started).TotalSeconds -lt 3) {
                throw 'Port-forward does not start. Check -Port and the status command.'
            }
            Write-Host 'Connection lost. Reconnecting ...'; Start-Sleep -Seconds 1
        }
    }
    'stop' {
        kubectl @kn scale deployment/web statefulset/db --replicas=0; Assert-Success
        Write-Host 'Stopped. Data and Secret are kept. Start again: deploy -SkipBuild -Tag TAG'
    }
    'reset' {
        if ($ConfirmNamespace -cne $ns) {
            throw "This DELETES namespace $ns in '$Context' including the database. Add: -ConfirmNamespace $ns"
        }
        kubectl @k delete namespace $ns
    }
}
