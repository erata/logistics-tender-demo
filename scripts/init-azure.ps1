# Creates .env.azure for compose.azure.yaml. Never overwrites an existing file.
$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot '..\.env.azure'
if (Test-Path $path) { Write-Host '.env.azure already exists. Nothing changed.'; exit 0 }
$bytes = New-Object byte[] 16
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
# SQL Server wants upper case, lower case, digits and a symbol.
@(
    'SERVICEBUS_SQL_PASSWORD=Sb-' + (-join ($bytes | ForEach-Object { $_.ToString('x2') })) + '-A1'
    '# The Service Bus emulator and its SQL Server need license acceptance. Read the terms linked in'
    '# docs/azure.md, then remove the # in front of the next line.'
    '# ACCEPT_EULA=Y'
) | Out-File -FilePath $path -Encoding ascii -NoClobber
Write-Host 'Created .env.azure. Read docs/azure.md#license-terms and set ACCEPT_EULA=Y there before the first start.'
