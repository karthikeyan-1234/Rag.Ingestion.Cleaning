# Least privilege: the ingestion service may compute HMACs and nothing else (no key read, export, rotate or delete).
path "transit/hmac/rag-pii-*" {
  capabilities = ["update"]
}
