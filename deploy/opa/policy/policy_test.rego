package rag.privacy_test

import data.rag.privacy

test_known_tenant if privacy.policy.defaultMode == "Redact" with input as {"tenant": "t1"}

test_unknown_tenant_is_undefined if not privacy.policy with input as {"tenant": "nobody"}

valid_modes := {"AuditOnly", "Pseudonymize", "Redact", "QuarantineOnDetection"}

# Release gate for every tenant in data.json.
test_every_tenant_is_safe if {
	every _, t in data.tenants {
		valid_modes[t.defaultMode]
		t.defaultMode != "AuditOnly"
		t.minimumConfidence >= 0
		# Above 0.4, Presidio phone matches without a context word are dropped.
		t.minimumConfidence <= 0.4
		every category in ["PaymentCard", "CustomSecret", "NationalOrTaxId"] {
			object.get(t, ["categoryOverrides", category], t.defaultMode) != "AuditOnly"
		}
	}
}
