# Production-readiness review and iteration 6

## Verdict: not ready for production
It is much closer: there is now a deployable worker, and the path from queue to index has run end to end. It has
still never been built from real NuGet packages, and Arabic person-name detection has never run. I would not sign
off on either.

## Weak points found and fixed
| Weak point | Why it blocks a deployment | Fix |
|---|---|---|
| Queue libraries log whole messages at Debug, and C# records print every field | Raw document text in logs | Every type carrying text overrides `ToString`; tested |
| Card recognizer missed Mastercard 2-series, Maestro and 18-19 digit cards | Card numbers indexed in clear | Extra patterns in the registry (see the limit below) |
| A tenant threshold above 0.4 dropped phone numbers that had no context word | Silent leak by configuration | OPA policy test and the service both refuse it |
| No worker: retry, dead-letter and back-pressure were only described | Nothing to deploy | Rebus over PostgreSQL, with encrypted messages |
| One vault call per value | Latency and load grow with the document | VaultSharp, HMAC `batch_input` |
| The service read a token file itself | A credential inside the process | OpenBao Agent attaches the token (`use_auto_auth_token = "force"`) |
| Policy was application configuration | No policy tests or decision log, changes ride with the app | Open Policy Agent |
| PII could travel over plain HTTP by default | Interception | Start-up refuses off-host `http://` unless declared |
| OpenBao only ever run as `-dev` | No durability, TLS or audit | `server.hcl` with Raft, TLS and a declarative audit device |
| No OpenBao readiness check | Traffic sent to a broken instance | Health check |
| Recall rested on a few dozen hand-written lines | Gaps stay invisible (the card gap did) | `tools/eval_synthetic.py` |

## The "what stays custom" list, revisited
| Code | Result |
|---|---|
| Card, Luhn, IBAN, phone, email, SSN, Emirates ID, password patterns | **Deleted** (`LocalPatternDetector`). Presidio's recognizers plus YAML entries do all detection. IbanNet dropped |
| Script routing (language detector) | **Deleted.** Two Unicode-block regexes |
| Paragraph segmenter | **Deleted.** A short fixed-window splitter with overlap |
| OpenBao HTTP client | **Replaced** by VaultSharp, verified against OpenBao 2.4.1 |
| Configuration policy provider | **Replaced** by OPA. About 30 lines call its REST API; the official .NET SDK would add several dependencies for one POST |
| Overlap merge and redaction | **Kept.** Presidio Anonymizer covered every character in my two overlap tests, so it is not unsafe. It would send raw text over another network hop, and the strictest-action rule and vault tokens would still be ours |
| Sanitiser and detection view | **Kept.** .NET does the normalisation; the rest is a few rules. The view now also folds line breaks, which fixes wrapped card numbers and IBANs |
| Quality gate | **Kept** as a threshold check. Better signals belong upstream (Docling confidence) |
| `RagHandoff` | **Kept** as a contract. Docling `HybridChunker` chunks |

Custom C# in the library went from about 1,680 to 1,470 lines, and the worker adds about 140. The larger change is
that no hand-written detection, vault protocol or queue logic remains.

## Known limits of detection
Synthetic run, 200 values per type, `en_core_web_sm`, threshold 0.4:
* Email, IBAN, US SSN, phone (AE, SA, US, GB, IN; national and international): 100%.
* Cards: 85.5% overall. In a per-brand run of 60 each, the only misses were **Maestro with no card word nearby**
  (60 of 60, by design: a bare 12-19 digit run is too broad to redact) and the obsolete 15-digit JCB range.
  The Arabic card-word boost did not work with the blank sandbox model. If Maestro matters, either raise that
  recognizer's score (more over-redaction) or ship a small Luhn-checking recognizer in the analyzer image.
* Over-redaction: Luhn-valid reference numbers are treated as cards; the new patterns have no Luhn check.
* National-format phones are found only for the configured regions.
* This is synthetic data. It is not a recall figure for your documents, and person names are not scored.

## Release blockers
| # | Gap | What closes it |
|---|---|---|
| 1 | Never built from NuGet or run under xUnit; retries and circuit breaking never exercised (stubbed) | Run CI, commit `packages.lock.json` |
| 2 | Npgsql used here was 4.1.14 built from source, much older than the NuGet release | Run the worker tests with the real packages |
| 3 | Arabic NER never run | Stanza image; measure on real anonymised pages; compare CAMeL Tools or a transformers model |
| 4 | No PHI or Address recognizer (PHI tenants are held) | Presidio `GLiNERRecognizer`, evaluated on your data |
| 5 | Presidio and OPA have no caller authentication | mTLS (Linkerd or Istio) and network policy |
| 6 | OpenBao tested as one node with manual unseal | 3-5 nodes, KMS/HSM seal, tested backup and restore |
| 7 | Compose file names a placeholder image; no worker image | Build and pin by digest (`dotnet publish /t:PublishContainer` for the worker) |
| 8 | No metrics export, alerts or SLOs | OpenTelemetry; alert on deferral, quarantine and error-queue depth |

## Further debts
* The database transaction stays open while a message is processed. Load-test connection use and long documents.
* Delivery is at-least-once: the indexer must upsert by `IdempotencyKey`.
* Deferral delays are truncated to whole seconds.
* The error queue keeps messages encrypted, but its exception details are stored in clear headers.
* No key-rotation procedure for the message encryption key.
* Readiness does not check OPA or PostgreSQL.
* A document is held in memory several times over. Gitleaks entropy and keyword filters are not carried over.
* `OriginalFileName`, `ExtraNotes` and `LayoutMapJson` are not scanned. The worker never forwards them.

## Evidence
59 tests passed against live Presidio (engine 2.2.366, `en_core_web_sm`, blank Arabic model), OPA 1.9.0, OpenBao 2.4.1
with an Agent, and PostgreSQL 16. They ran under a stand-in xUnit runner with a stub for the resilience package.
VaultSharp 1.17.5.1, Rebus 8.11.0, Rebus.PostgreSql 9.1.1 and Rebus.ServiceProvider 10.8.0 were compiled from their
tagged or current source, not restored from NuGet. The worker was started and both health endpoints returned 200.
The production-mode OpenBao file was run locally with test paths. This iteration has not been independently reviewed.
