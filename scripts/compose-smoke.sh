#!/usr/bin/env bash
# Checks the running Compose stack, restarts database and web, and checks that the data is still there.
set -euo pipefail
cd "$(dirname "$0")/.."
# MSYS_NO_PATHCONV: keeps Git Bash on Windows from rewriting arguments.
export MSYS_NO_PATHCONV=1
smoke() { docker compose exec -T web dotnet LogisticsTenderDemo.dll smoke "$@"; }

output="$(smoke)" || { echo "$output"; exit 1; }
echo "$output"
contract="$(printf '%s\n' "$output" | sed -n 's/^SMOKE_CONTRACT_ID=//p' | tr -d '\r')"

echo "Restarting db and web ..."
docker compose restart db web
docker compose up -d --wait --no-recreate db web
smoke --verify-contract "$contract"

address="$(docker compose port web 8080)"
ready="$(curl --silent --max-time 15 "http://$address/health/ready" || true)"
if [ "$ready" != "Healthy" ]; then
  echo "ERROR: http://$address is not answered by this app. Another program may use the port: change WEB_PORT in .env." >&2
  exit 1
fi
echo "$ready from the host at http://$address"
echo "COMPOSE SMOKE PASSED"
