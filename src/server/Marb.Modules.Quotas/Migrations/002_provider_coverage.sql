-- Provider credentials/ownership and quota coverage are both security-owned.
-- A binding change makes any earlier verified provider scan stale. Serialize
-- with the existing ledger lock so reservation admission and invalidation
-- cannot race. Existing capacity holds and committed totals are retained.
CREATE FUNCTION marb_quotas.invalidate_provider_coverage() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
    PERFORM pg_catalog.pg_advisory_xact_lock(742083190125);
    UPDATE marb_quotas.accounts
       SET coverage_verified=false,
           reconciled_at=GREATEST(reconciled_at,NEW.updated_at)
     WHERE household_id=NEW.household_id
       AND scope_kind=NEW.scope_kind
       AND scope_id=NEW.scope_id;
    RETURN NEW;
END;
$$;
CREATE TRIGGER invalidate_provider_coverage AFTER INSERT OR UPDATE
ON marb_authorization.provider_bindings
FOR EACH ROW EXECUTE FUNCTION marb_quotas.invalidate_provider_coverage();

-- Preexisting coverage may have been attested before binding changes were
-- tracked. Require a fresh verified scan; retain usage and all reservations.
UPDATE marb_quotas.accounts
   SET coverage_verified=false,
       reconciled_at=GREATEST(reconciled_at,clock_timestamp())
 WHERE coverage_verified;
