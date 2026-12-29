# Tenant privacy policy. The service asks POST /v1/data/rag/privacy/policy {"input":{"tenant":"..."}}.
# An unknown tenant leaves the rule undefined, and the service then holds the document.
package rag.privacy

policy := data.tenants[input.tenant]
