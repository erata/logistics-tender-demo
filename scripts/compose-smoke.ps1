# Checks the running Compose stack, restarts database and web, and checks that the data is still there.
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')
function Assert-Success { if ($LASTEXITCODE -ne 0) { throw "The last command failed with exit code $LASTEXITCODE." } }

$output = docker compose exec -T web dotnet LogisticsTenderDemo.dll smoke
$output | Write-Host
Assert-Success
$contract = ($output | Where-Object { $_ -match '^SMOKE_CONTRACT_ID=' }) -replace '^SMOKE_CONTRACT_ID=', ''

Write-Host 'Restarting db and web ...'
docker compose restart db web; Assert-Success
docker compose up -d --wait --no-recreate db web; Assert-Success
docker compose exec -T web dotnet LogisticsTenderDemo.dll smoke --verify-contract $contract; Assert-Success

$address = docker compose port web 8080; Assert-Success
$ready = try { (Invoke-WebRequest "http://$address/health/ready" -UseBasicParsing -TimeoutSec 15).Content } catch { '' }
if ($ready -ne 'Healthy') {
    throw "http://$address is not answered by this app. Another program may use the port: change WEB_PORT in .env."
}
Write-Host "$ready from the host at http://$address"
Write-Host 'COMPOSE SMOKE PASSED'
