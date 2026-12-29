# Creates .env.observability with a random Grafana admin password. Never overwrites an existing file.
$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot '..\.env.observability'
if (Test-Path $path) { Write-Host '.env.observability already exists. Nothing changed.'; exit 0 }
$bytes = New-Object byte[] 16
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
'GRAFANA_ADMIN_PASSWORD=' + (-join ($bytes | ForEach-Object { $_.ToString('x2') })) |
    Out-File -FilePath $path -Encoding ascii -NoClobber
Write-Host 'Created .env.observability. Sign in to Grafana as admin with GRAFANA_ADMIN_PASSWORD. Keep this file private.'
