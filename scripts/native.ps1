# Runs the app with the .NET SDK on this machine. Only PostgreSQL runs in Docker.
# Usage: scripts\native.ps1 run | migrate | smoke [-VerifyContract ID]
param(
    [ValidateSet('run', 'migrate', 'smoke')][string]$Command = 'run',
    [string]$VerifyContract
)
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')
if (-not (Test-Path .env)) { throw 'Run scripts\init-env.ps1 first.' }

$settings = @{}
Get-Content .env | Where-Object { $_ -match '^\w+=' } | ForEach-Object {
    $name, $value = $_ -split '=', 2
    $settings[$name] = $value.Trim()
}
$dbPort = if ($settings.DB_PORT) { $settings.DB_PORT } else { '15432' }
function Assert-Success { if ($LASTEXITCODE -ne 0) { throw "The last command failed with exit code $LASTEXITCODE." } }

$names = 'ConnectionStrings__Default', 'DemoAuth__Password', 'ASPNETCORE_ENVIRONMENT', 'ASPNETCORE_URLS'
$app = 'run', '--project', 'src/LogisticsTenderDemo', '--no-build', '--no-launch-profile', '--'
try {
    # On the host, the database is "localhost" plus the published port. Inside containers it is "db:5432".
    $env:ConnectionStrings__Default = "Host=localhost;Port=$dbPort;Database=logistics;Username=logistics;Password=$($settings.POSTGRES_PASSWORD)"
    $env:DemoAuth__Password = $settings.DEMO_PASSWORD
    $env:ASPNETCORE_ENVIRONMENT = 'Development'

    if ($Command -eq 'run') {
        docker compose up -d --wait db; Assert-Success
        Start-Sleep -Seconds 2
        $client = New-Object Net.Sockets.TcpClient
        try { $client.Connect('127.0.0.1', [int]$dbPort) }
        catch { throw "PostgreSQL runs, but port $dbPort is not reachable. Change DB_PORT in .env (see docs/deployment.md, Troubleshooting)." }
        finally { $client.Dispose() }
    }
    if ($Command -ne 'smoke') {
        dotnet build src/LogisticsTenderDemo; Assert-Success
        dotnet @app migrate; Assert-Success
    }
    if ($Command -eq 'run') {
        $env:ASPNETCORE_URLS = 'http://localhost:5141'
        dotnet @app
    }
    if ($Command -eq 'smoke') {
        $extra = if ($VerifyContract) { '--verify-contract', $VerifyContract } else { @() }
        dotnet @app smoke --url http://localhost:5141 @extra; Assert-Success
    }
}
finally {
    # Do not leave passwords in the calling PowerShell session.
    foreach ($name in $names) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
}
