-- Canonicalize only the uniqueness key. Preserve the original account
-- reference and ciphertext purpose. Ambiguous aliases fail rather than merge.
-- The CASE expression prevents UUID casts for Nextcloud names.
CREATE UNIQUE INDEX provider_account_canonical_unique ON marb_authorization.provider_bindings
    (provider, (CASE WHEN provider IN ('immich','jellyfin')
        THEN (account_reference::uuid)::text
        ELSE lower(account_reference COLLATE "C") END));

ALTER TABLE marb_authorization.provider_bindings ADD CONSTRAINT provider_reference_shape CHECK (
    CASE WHEN provider IN ('immich','jellyfin') THEN
        account_reference COLLATE "C" ~ '^([0-9A-Fa-f]{32}|[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})$'
        AND account_reference::uuid <> '00000000-0000-0000-0000-000000000000'::uuid
    WHEN provider='nextcloud' THEN
        account_reference COLLATE "C" ~ '^[A-Za-z0-9_.-]{1,128}$'
        AND account_reference NOT IN ('.','..')
    ELSE false END
);
