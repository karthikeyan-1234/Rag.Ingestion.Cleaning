# Response to the architecture review, and four revision iterations

> Written after iteration 4. `PRODUCTION_CRITIQUE.md` supersedes its service table, test counts and risk list.

## Read this first
* **Re-process anything indexed with `clean-2.0`.** That version could leave detected PII in clear (details below).
  The new `PipelineVersion` is `clean-3.0`.
* **PHI-regulated tenants are now held, not indexed.** No shipped recognizer detects medical data or addresses.
  The old code marked such documents ready anyway.
* **Not yet verified:** a build against the real NuGet packages and xUnit (NuGet was unreachable), Arabic name
  recall (no Arabic NER model was available), GLiNER, and production OpenBao/Presidio deployment.

## Verdict on each review point
| Review claim | Verdict | What was done |
|---|---|---|
| Nine `*_2.cs` duplicates break the build | **Not found** in either upload | Nothing. Check the reviewer's working copy |
| Floating package versions; pin to net8.0 | Floating: **valid**. net8.0: **wrong** (.NET 8 and 9 support ended 10 Nov 2026) | net10.0, pinned versions |
| Microsoft.Agents.AI / Extensions.AI removed | Not a defect: this stage does not use them | Not re-added |
| DI prerequisites not checked | **Valid** | Host start-up check, plus default adapters |
| Raw tenant id on spans | **Partly valid** (privacy more than cardinality; metrics never carried it) | Salted HMAC key, or omitted |
| NTextCat brittle; use fastText / Lingua | **Valid** problem, different fix | Unicode-script routing (no model). Lingua can plug into `ILanguageDetector`. fastText is archived and `lid.176` is CC BY-SA |
| NER gaps, offsets, ZWJ/ZWNJ | **Valid**, and worse than stated | Detection view, both-language analysis of mixed text, local second layer |
| One detector failure quarantines all | Intentional fail-closed. Indexing on partial coverage would be unsafe | Kept, but outages are now `DeferredForRetry` |
| No local vault | **Valid** | OpenBao Transit adapter, tested against OpenBao 2.4.1 |
| HashiCorp Vault as open-source option | **Wrong**: Vault is under the Business Source License | OpenBao only |
| Allocations from `Substring` | Minor; output rebuild already appends ranges | No change |
| No tests for overlap or egress escalation | **Wrong**: both existed. Golden corpus was missing | Golden corpus added |
| BeforeAIInvoke / tool-call caps untested | Out of scope: no such code here | Belongs to the agent/retrieval service |
| Add RAG bridge and eval gates | **Valid** | `RagHandoff`; golden recall gate. Ragas/DeepEval/promptfoo stay offline |

### Do not merge the review's two code samples
* `OpenBaoTransitPseudonymVault` never calls OpenBao. `string.GetHashCode()` is randomised per process, so tokens
  change on restart; it is unkeyed, 32-bit, and embeds the tenant id in indexed text.
* `CleanupToRagBridge` compares `PrimaryLanguage` with `"ara"`, but the pipeline emits `"ar"`, so it never matches.
  It would also chunk every English policy as technical documentation.

## Iterations
Each diff is in `docs/iterations/`.

### Iteration 1: leaks and fail-open paths
**Critique of the original (each reproduced by a failing test):**
1. Overlap resolution dropped the losing span, leaving its extra characters in clear.
2. It could also discard a `QuarantineOnDetection` finding before the policy was applied.
3. Indexing passed `forExternalModelEgress: false`, so audit-only PII reached the index.
4. A detector timeout threw instead of quarantining.
5. PHI tenants passed with no PHI detector.
6. Invisible Unicode tag characters (a prompt-injection carrier) survived sanitising.
7. A noncharacter such as U+FFFE crashed the sanitiser.
8. Arabic-Indic digits, a zero-width joiner, or Arabic text touching a number evaded the regexes.

**Changes:** union merge with strictest action, egress default, coverage check, cancellation filters, detection view,
segment overlap, start-up check.

### Iteration 2: open-source adapters
**Critique of iteration 1:** Presidio was still the only detector; nothing covered secrets; language routing needed an
external profile; mixed Arabic/English paragraphs were analysed in one language; no vault or policy provider.

**Changes:** `LocalPatternDetector`, `ScriptLanguageDetector`, `OpenBaoTransitPseudonymVault`,
`ConfigurationPrivacyPolicyProvider`; NTextCat removed.

### Iteration 3: operations
**Critique of iteration 2:** a brief outage flooded manual review; no RAG handoff; tenant id on spans; never run
against a real analyzer. Running it showed that **the original `recognizers.yaml` does not load** as a registry file
in presidio-analyzer 2.2.366.

**Changes:** `DeferredForRetry`, `RagHandoff`, telemetry key, golden corpus, YAML layout, deploy notes.

### Iteration 4: independent adversarial review
A separate reviewer agent that had not seen the design reasoning found 12 reproducible defects in iteration 3:
Emirates ID and phone formats that leaked, wrapped IBAN/card numbers, silently ignored policy typos,
`MinimumConfidence=40` switching detection off, recoverable vault errors treated as permanent, prose redacted as
secrets or cards, inconsistent phone tokens, combining-mark evasion, and blank language settings.
All twelve are fixed with tests. **The reviewer did not re-check these fixes.**

## Open-source choice per service
| Service logic | In use | Alternatives considered | Why |
|---|---|---|---|
| Extraction / layout (upstream) | Docling | Apache Tika | Already the pipeline's choice |
| Unicode sanitising | .NET BCL | ICU4N | Small, deterministic |
| Quality gate | In-house rules | Ragas, DeepEval (offline) | Hot path must be cheap |
| Language routing | Script ranges | Lingua .NET ports, fastText, NTextCat | Two scripts, short segments |
| Segmentation | In-house | ICU break iterators | Needs exact UTF-16 offsets |
| NER PII | Presidio | GLiNER (via Presidio) for PHI/Address | Self-hosted |
| Structured PII and secrets | Presidio + local rules | libphonenumber, gitleaks, detect-secrets | Independent second layer. Prefer libphonenumber if you serve many countries |
| Redaction | In-house | Presidio Anonymizer | Needs deterministic vault tokens and strictest-action merge |
| Tokenisation | OpenBao Transit | Vault (not open source) | Key never leaves the server |
| Policy | Configuration | Open Policy Agent, OpenFeature | Adopt OPA when rules need central governance |
| Resilience | Microsoft.Extensions.Http.Resilience (Polly) | hand-written retries | Standard |
| Telemetry | .NET Activity/Meter | OpenTelemetry exporters | Already compatible |
| Chunking (downstream) | Docling HybridChunker (suggested) | Chonkie | Token-aware, keeps table headers |

## How it was tested
55 tests passed on .NET 10 with a stand-in xUnit runner and a compile stub for the resilience package (so retries and
circuit breaking were **not** exercised). The full-stack test used the real presidio-analyzer 2.2.366 engine with the
shipped YAML behind a small test HTTP wrapper (spaCy `en_core_web_sm`, blank Arabic model instead of Stanza) and an
OpenBao 2.4.1 dev server.

## Remaining risks
* Arabic person names: measure recall on real anonymised pages before production.
* Secrets made only of letters are not caught by the assignment rule.
* Regex rules cover UAE formats plus `+` international numbers, not every national format.
* Retrieval budgets in `RagHandoff` are untuned starting values.
* Tenant ACL enforcement belongs to the indexer and retriever and is not covered here.
