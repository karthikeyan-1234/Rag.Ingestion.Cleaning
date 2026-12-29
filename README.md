# Rag.Ingestion.Cleaning

Post-extraction guard stage (.NET 10): sanitize, quality gate, PII protection, RAG handoff, and a queue worker.

| Concern | Component |
|---|---|
| Detection | Presidio Analyzer (`deploy/presidio`), with gitleaks rules |
| Tenant policy | Open Policy Agent (`deploy/opa`) |
| Pseudonym tokens | OpenBao Transit through OpenBao Agent (`deploy/openbao`), VaultSharp |
| Queue, retries, dead-letter | Rebus over PostgreSQL (`worker/`) |

**Setup guide:** open `docs/guide.html`: Linux and single-node K3s deployment (ArjunServer, overlay in `deploy/arjunserver`), with output previews.

## Run the worker
Set `Worker__ConnectionString`, `Worker__MessageEncryptionKey` (`openssl rand -base64 32`) and the addresses in
`worker/appsettings.json`, then `dotnet run --project worker`. Readiness is `/health/ready`.

Producers send `CleanDocument` to `rag-clean` with the same encryption key and the System.Text.Json serializer.

| Outcome | Worker action |
|---|---|
| `ReadyForIndexing` | `DocumentCleaned` to `rag-index` (upsert by `IdempotencyKey`) |
| `DeferredForRetry` | deferred 30 s, 2 min, 10 min, 1 h, then `DocumentHeld` to `rag-review` |
| `QuarantinedForManualReview`, `BlockedByPolicy` | `DocumentHeld` to `rag-review` (no text) |
| Handler crash | retried, then `rag-clean-error` |

## Use as a library
```csharp
services.AddCleanupStage(config)
        .AddOpaPrivacyPolicies(config)
        .AddOpenBaoPseudonymVault(config);
```

`http://` is accepted only for loopback addresses. Set `AllowPlaintext` on a section only where a mesh encrypts the hop.
`IndexingLeavesTrustBoundary` defaults to `true`: audit-only categories are redacted before indexing.

## Test
```bash
opa test deploy/opa/policy
dotnet test tests
```
Live tests skip unless their variables are set: `PRESIDIO_URL`, `OPA_URL` (serving `deploy/opa/policy`),
`BAO_AGENT_URL` (transit keys `rag-pii-t1`, `rag-pii-t2`) and `RAG_PG` (PostgreSQL connection string).

Phone numbers written without `+` are found for the `supported_regions` of `PhoneRecognizer` in
`deploy/presidio/recognizers.yaml`.

Upgrading from the previous version changes token values for some inputs: re-index, or do it before production tokens exist.
