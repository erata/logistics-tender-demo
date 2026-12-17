#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ -f .env.keycloak ]]; then echo ".env.keycloak already exists. Nothing changed."; exit 0; fi
umask 077
set -C
for key in KC_CLIENT_SECRET BUYER_PASSWORD ALPHA_PASSWORD BETA_PASSWORD; do
    printf '%s=%s\n' "$key" "$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"
done > .env.keycloak
echo 'Created .env.keycloak. Keep this file private.'
