#!/usr/bin/env bash
# Runs the app with the .NET SDK on this machine. Only PostgreSQL runs in Docker.
# Usage: scripts/native.sh run | migrate | smoke [--verify-contract ID]
set -euo pipefail
cd "$(dirname "$0")/.."
command="${1:-run}"; [ $# -gt 0 ] && shift
[ -f .env ] || { echo "Run scripts/init-env.sh first." >&2; exit 1; }
value() { sed -n "s/^$1=//p" .env | tr -d '\r' | head -n 1; }

db_port="$(value DB_PORT)"
# On the host, the database is "localhost" plus the published port. Inside containers it is "db:5432".
export ConnectionStrings__Default="Host=localhost;Port=${db_port:-15432};Database=logistics;Username=logistics;Password=$(value POSTGRES_PASSWORD)"
export DemoAuth__Password="$(value DEMO_PASSWORD)"
export ASPNETCORE_ENVIRONMENT=Development
app=(dotnet run --project src/LogisticsTenderDemo --no-build --no-launch-profile --)

case "$command" in
  run)
    docker compose up -d --wait db
    sleep 2
    (exec 3<>"/dev/tcp/127.0.0.1/${db_port:-15432}") 2>/dev/null || {
      echo "ERROR: PostgreSQL runs, but port ${db_port:-15432} is not reachable. Change DB_PORT in .env (see docs/deployment.md, Troubleshooting)." >&2
      exit 1
    }
    dotnet build src/LogisticsTenderDemo
    "${app[@]}" migrate
    ASPNETCORE_URLS=http://localhost:5141 exec "${app[@]}" ;;
  migrate)
    dotnet build src/LogisticsTenderDemo
    "${app[@]}" migrate ;;
  smoke)
    "${app[@]}" smoke --url http://localhost:5141 "$@" ;;
  *) echo "Unknown command: $command" >&2; exit 2 ;;
esac
