# Creates .env with random local passwords. Never overwrites an existing file.
$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot '..\.env'
if (Test-Path $path) { Write-Host '.env already exists. Nothing changed.'; exit 0 }
function New-Password {
    $bytes = New-Object byte[] 16
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    -join ($bytes | ForEach-Object { $_.ToString('x2') })
}
@("POSTGRES_PASSWORD=$(New-Password)", "DEMO_PASSWORD=$(New-Password)", 'WEB_PORT=8080', 'DB_PORT=15432') |
    Set-Content -Path $path -Encoding ascii
Write-Host 'Created .env. Sign in with the value of DEMO_PASSWORD.'
