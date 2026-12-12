CREATE SCHEMA marb_authorization;
CREATE TABLE marb_authorization.grants (
    id uuid PRIMARY KEY,
    household_id uuid NOT NULL,
    scope_kind text NOT NULL CHECK(scope_kind IN ('PrivateUser','HouseholdLibrary')),
    scope_id uuid NOT NULL CHECK(scope_kind <> 'HouseholdLibrary' OR scope_id=household_id),
    resource_id uuid NOT NULL,
    grantee_id uuid NOT NULL,
    issuer_id uuid NOT NULL,
    operation text NOT NULL,
    expires_at timestamptz NOT NULL,
    lifetime_ticks bigint NOT NULL CHECK(lifetime_ticks>0),
    revoked_at timestamptz,
    FOREIGN KEY(household_id,grantee_id) REFERENCES marb_identity.users(household_id,id),
    FOREIGN KEY(household_id,issuer_id) REFERENCES marb_identity.users(household_id,id)
);
CREATE INDEX grants_lookup ON marb_authorization.grants(household_id,scope_kind,scope_id,resource_id,grantee_id,operation)
    WHERE revoked_at IS NULL;
CREATE TABLE marb_authorization.provider_bindings (
    household_id uuid NOT NULL REFERENCES marb_identity.household(id),
    scope_kind text NOT NULL CHECK(scope_kind IN ('PrivateUser','HouseholdLibrary')),
    scope_id uuid NOT NULL CHECK(scope_kind <> 'HouseholdLibrary' OR scope_id=household_id),
    provider text NOT NULL,
    account_reference text NOT NULL,
    protected_credential text NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY(household_id,scope_kind,scope_id,provider),
    UNIQUE(provider,account_reference)
);

-- Disabling an account permanently revokes both its issued and received grants.
-- A later re-enable cannot silently resurrect a previously authorized share.
CREATE FUNCTION marb_authorization.revoke_disabled_user_grants() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
    UPDATE marb_authorization.grants SET revoked_at=clock_timestamp()
    WHERE household_id=NEW.household_id AND revoked_at IS NULL
      AND (issuer_id=NEW.id OR grantee_id=NEW.id);
    RETURN NEW;
END;
$$;
CREATE TRIGGER revoke_disabled_user_grants AFTER UPDATE OF disabled ON marb_identity.users
FOR EACH ROW WHEN (NEW.disabled AND NOT OLD.disabled)
EXECUTE FUNCTION marb_authorization.revoke_disabled_user_grants();
