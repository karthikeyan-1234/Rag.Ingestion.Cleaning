# OpenBao Agent beside the service. It logs in with AppRole, renews its token and attaches it to every request,
# so the application holds no OpenBao credential. The listener must stay on loopback.
vault {
  address = "https://openbao:8200"
  ca_cert = "/etc/openbao/tls/ca.pem"
}

auto_auth {
  method "approle" {
    config = {
      role_id_file_path                   = "/etc/openbao/role-id"
      secret_id_file_path                 = "/etc/openbao/secret-id"
      remove_secret_id_file_after_reading = false
    }
  }
}

api_proxy {
  use_auto_auth_token = "force"
}

listener "tcp" {
  address     = "127.0.0.1:8100"
  tls_disable = true
}
