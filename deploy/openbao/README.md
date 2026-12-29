# OpenBao pseudonym vault

Server: `server.hcl` (Raft, TLS, audit). `bao server -dev` is for tests only. Initialise and unseal per the OpenBao
documentation; use a KMS or HSM auto-unseal in production.

Once per environment (operator token):

```bash
bao secrets enable transit
bao policy write rag-cleaning rag-cleaning.hcl
bao auth enable approle
bao write auth/approle/role/rag token_policies=rag-cleaning
```

Once per tenant (`key_size` is required for `type=hmac`):

```bash
bao write transit/keys/rag-pii-<tenantId> type=hmac key_size=32
```

Run `bao agent -config=agent.hcl` beside the service. The service talks only to the agent on `127.0.0.1:8100`, and
the agent replaces whatever token the client sends. Anything that can reach that port can compute HMACs, so keep it on
loopback in a pod of its own.

**Rotation:** `Cleanup:OpenBao:KeyVersion` pins the version used for tokens. Rotating a key changes nothing until you
raise it, and raising it must be accompanied by a re-index and a new `PipelineVersion`.

`operator.hcl` is the day-to-day operator policy. Create that login and test it before revoking the root token (guide, step 6).
