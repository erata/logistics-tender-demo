#!/usr/bin/env bash
# Creates .env with random local passwords. Never overwrites an existing file.
set -euo pipefail
cd "$(dirname "$0")/.."
if [ -f .env ]; then echo ".env already exists. Nothing changed."; exit 0; fi
random() { od -An -N16 -tx1 /dev/urandom | tr -d ' \n'; }
umask 077
printf 'POSTGRES_PASSWORD=%s\nDEMO_PASSWORD=%s\nWEB_PORT=8080\nDB_PORT=15432\n' "$(random)" "$(random)" > .env
echo "Created .env. Sign in with the value of DEMO_PASSWORD."
