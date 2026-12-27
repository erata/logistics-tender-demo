#!/usr/bin/env bash
# Creates .env.azure for compose.azure.yaml. Never overwrites an existing file.
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ -f .env.azure ]]; then echo ".env.azure already exists. Nothing changed."; exit 0; fi
umask 077
set -C
# SQL Server wants upper case, lower case, digits and a symbol.
cat > .env.azure <<ENV
SERVICEBUS_SQL_PASSWORD=Sb-$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')-A1
# The Service Bus emulator and its SQL Server need license acceptance. Read the terms linked in
# docs/azure.md, then remove the # in front of the next line.
# ACCEPT_EULA=Y
ENV
echo 'Created .env.azure. Read docs/azure.md#license-terms and set ACCEPT_EULA=Y there before the first start.'
