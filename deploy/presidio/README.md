# Presidio analyzer (local, no external calls)

Verified against Presidio docs/source: the three `*_CONF_FILE` environment variables, container port 3000,
unified recognizer YAML (`supported_languages` with per-language `context`, `type: custom`, inline `patterns`).
NOT verified end to end: the Arabic NER quality and the exact keys your pinned Presidio version accepts. Run the checks below.

## Smoke tests
```bash
curl -s localhost:5002/health
curl -s localhost:5002/analyze -H 'content-type: application/json' -d \
 '{"text":"Emirates ID 784-1990-1234567-1, call +971 50 123 4567, mail a@b.com","language":"en"}'
curl -s localhost:5002/analyze -H 'content-type: application/json' -d \
 '{"text":"رقم الهوية 784-1990-1234567-1 والهاتف 0501234567","language":"ar"}'
```
Expect AE_EMIRATES_ID, PHONE_NUMBER, EMAIL_ADDRESS for both languages. A 4xx for `ar` means the language is not
registered in all three YAML files (they must list identical `supported_languages`).

## Arabic NER upgrade path (decide in the bake-off)
1. Stanza `ar` (baseline above, no extra code).
2. Presidio's HuggingFace NER recognizer pointing at an Arabic NER model (recent releases; check your version).
3. A multilingual GLiNER recognizer also covers custom labels such as MEDICAL_CONDITION, MEDICATION and ADDRESS,
   which `PresidioOptions.EntityMap` already maps to MedicalRecordOrPhi / Address.
Measure per-category recall on 30-50 real, anonymised Arabic and bilingual policy pages before choosing.

## Operational notes
* Run the .NET host with ICU available (do not set InvariantGlobalization=true): NFKC normalization needs it.
* Do not expose port 5002 outside the cluster/network; the analyzer receives raw document text.
* **Zero egress:** Presidio's email recognizer uses `tldextract`, which tries to download the public suffix list on
  first use. Pre-populate its cache at image build (`TLDEXTRACT_CACHE`), then confirm the first request is fast with
  egress blocked.
* **PHI and Address** have no recognizer in this configuration. Tenants marked `IsPhiRegulated`, or requiring Address,
  are held (`detector_coverage_missing`) until you enable one (Presidio ships `GLiNERRecognizer`; install
  `presidio-analyzer[gliner]`, bake the model into the image) and add the category to
  `Cleanup:Presidio:CoveredCategories`. That setup has not been tested here.
* **Cards:** Maestro numbers are found only next to a card word. See `docs/PRODUCTION_CRITIQUE.md`.
* **Recall check:** `python tools/eval_synthetic.py <analyzer url>` after any change to the registry.

## Secret rules (from gitleaks)
The block between the `gitleaks` markers in `recognizers.yaml` is generated. To upgrade:

```bash
python tools/import_gitleaks.py <gitleaks.toml of the new release> deploy/presidio/recognizers.yaml <version>
```
Then run the tests and check false positives on your own documents: entropy and keyword filters are not carried over.
