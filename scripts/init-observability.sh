#!/usr/bin/env bash
# Creates .env.observability with a random Grafana admin password. Never overwrites an existing file.
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ -f .env.observability ]]; then echo ".env.observability already exists. Nothing changed."; exit 0; fi
umask 077
set -C
printf 'GRAFANA_ADMIN_PASSWORD=%s\n' "$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')" > .env.observability
echo 'Created .env.observability. Sign in to Grafana as admin with GRAFANA_ADMIN_PASSWORD. Keep this file private.'
