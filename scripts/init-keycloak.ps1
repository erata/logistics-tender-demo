# Local realm credentials, independent of the shared demo password.
$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot '..\.env.keycloak'
if (Test-Path $path) { Write-Host '.env.keycloak already exists. Nothing changed.'; exit 0 }
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
try {
    $values = foreach ($key in 'KC_CLIENT_SECRET', 'BUYER_PASSWORD', 'ALPHA_PASSWORD', 'BETA_PASSWORD') {
        $bytes = New-Object byte[] 32
        $rng.GetBytes($bytes)
        $key + '=' + [BitConverter]::ToString($bytes).Replace('-', '')
    }
    $values | Out-File -FilePath $path -Encoding ascii -NoClobber
}
finally { $rng.Dispose() }
Write-Host 'Created .env.keycloak. Keep this file private.'
