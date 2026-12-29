# Day-to-day operator login, so the root token can be revoked. Cannot read key material or secrets.
path "transit/keys/rag-pii-*" {
  capabilities = ["create", "read", "update"]
}
path "sys/policies/acl/rag-cleaning" {
  capabilities = ["create", "read", "update"]
}
path "sys/storage/raft/configuration" {
  capabilities = ["read"]
}
path "sys/storage/raft/snapshot" {
  capabilities = ["read"]
}
# Starting an emergency root token. It still needs a quorum of unseal keys to complete.
path "sys/generate-root-token/*" {
  capabilities = ["create", "read", "update", "delete"]
}
