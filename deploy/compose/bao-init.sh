#!/bin/sh
# Laptop setup only: configures a dev-mode OpenBao and writes the AppRole files the agent reads.
set -eu
export BAO_ADDR=http://openbao:8200 BAO_TOKEN=dev-only-root
until bao status >/dev/null 2>&1; do sleep 1; done
bao secrets enable transit 2>/dev/null || true
bao policy write rag-cleaning /init/rag-cleaning.hcl
bao write -f transit/keys/rag-pii-t1 type=hmac key_size=32
bao write -f transit/keys/rag-pii-t2 type=hmac key_size=32
bao auth enable approle 2>/dev/null || true
bao write auth/approle/role/rag token_policies=rag-cleaning
bao read -field=role_id auth/approle/role/rag/role-id > /approle/role-id
bao write -f -field=secret_id auth/approle/role/rag/secret-id > /approle/secret-id
chmod 0444 /approle/role-id /approle/secret-id
