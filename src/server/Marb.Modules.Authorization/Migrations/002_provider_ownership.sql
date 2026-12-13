-- Preserve the account identity even after removing its secret. This prevents old
-- provider locators from being interpreted under a different upstream principal.
ALTER TABLE marb_authorization.provider_bindings
    ADD COLUMN revoked_at timestamptz,
    ALTER COLUMN protected_credential DROP NOT NULL,
    ADD CONSTRAINT provider_binding_state CHECK ((revoked_at IS NULL) = (protected_credential IS NOT NULL));
