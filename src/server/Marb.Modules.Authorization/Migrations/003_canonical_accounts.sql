-- Canonicalize only the uniqueness key. Preserve the original provider account
-- reference in its ciphertext purpose and provider locator. Existing ambiguous
-- aliases fail the migration instead of silently merging credentials or scopes.
CREATE UNIQUE INDEX provider_account_canonical_unique ON marb_authorization.provider_bindings
    (provider, (CASE WHEN provider IN ('immich','jellyfin')
       THEN (account_reference::uuid)::text
       ELSE lower(account_reference COLLATE "C") END));
ALTER TABLE marb_authorization.provider_bindings ADD CONSTRAINT provider_reference_shape CHECK (
    CASE WHEN provider IN ('immich','jellyfin')
        THEN account_reference::uuid <> '00000000-0000-0000-0000-000000000000'::uuid
        WHEN provider='nextcloud' THEN account_reference COLLATE "C" ~ '^[A-Za-z0-9_.-]{1,128}
);

            AND account_reference NOT IN ('.','..')
        ELSE false END
);
