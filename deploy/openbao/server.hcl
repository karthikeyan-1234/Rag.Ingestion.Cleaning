# Production-mode OpenBao (not "-dev"): integrated Raft storage, TLS, and an audit log of every request.
# Run three or five nodes, add one retry_join block per peer, and use a KMS or HSM seal in place of manual unseal.
ui = false

storage "raft" {
  path    = "/var/lib/openbao/data"
  node_id = "bao-1"
}

listener "tcp" {
  address         = "0.0.0.0:8200"
  tls_cert_file   = "/etc/openbao/tls/server.pem"
  tls_key_file    = "/etc/openbao/tls/server.key"
  tls_min_version = "tls12"
}

api_addr     = "https://openbao:8200"
cluster_addr = "https://openbao:8201"

# Declared here so it cannot be switched off through the API. Inputs are HMACed in the log, not written in clear.
audit "file" "file" {
  options {
    file_path = "/var/log/openbao/audit.log"
  }
}
