BEGIN;
ALTER TABLE company ADD COLUMN storage_daily_xof integer NOT NULL DEFAULT 0 CHECK(storage_daily_xof>=0);
ALTER TABLE freight_arrival ADD COLUMN daily_xof integer NOT NULL DEFAULT 0 CHECK(daily_xof>=0);
CREATE FUNCTION company_storage_rate() RETURNS integer LANGUAGE sql STABLE AS $$
 SELECT storage_daily_xof FROM company
$$;
ALTER TABLE freight_arrival ALTER COLUMN daily_xof SET DEFAULT company_storage_rate();
ALTER TABLE freight_handover ADD COLUMN storage_xof bigint NOT NULL DEFAULT 0 CHECK(storage_xof BETWEEN 0 AND collected);

CREATE FUNCTION storage_charge(arrival timestamptz, rate integer, as_of timestamptz)
RETURNS bigint LANGUAGE sql IMMUTABLE STRICT AS $$
 SELECT greatest(0,ceil(extract(epoch FROM as_of-arrival)/86400)-7)::bigint * rate
$$;

CREATE OR REPLACE FUNCTION hand_over_freight(ref uuid,voyage integer,station integer,shift uuid,secret text,suffix text,agreed bigint)
RETURNS freight_handover LANGUAGE plpgsql AS $$
DECLARE result freight_handover; due bigint; expected_digest bytea; fee bigint;
BEGIN
 SELECT a.pickup_digest,CASE WHEN d.payment='dû' THEN d.xof ELSE 0 END,storage_charge(a.arrived_at,a.daily_xof,statement_timestamp()) INTO expected_digest,due,fee
 FROM freight_arrival a JOIN freight_deposit d USING(reference) JOIN freight_prereg p USING(reference)
 WHERE a.reference=ref AND p.trip_id=voyage AND p.destination=station FOR UPDATE OF a;
 IF NOT FOUND OR expected_digest IS DISTINCT FROM digest(secret,'sha256') THEN
    RAISE EXCEPTION USING ERRCODE='P1002',MESSAGE='Vérifier le code, le voyage, la destination et l’arrivée.';
 END IF;
 SELECT * INTO result FROM freight_handover WHERE reference=ref;
 IF FOUND THEN
    IF result.collected<>agreed OR result.session_id<>shift OR result.document_suffix<>suffix THEN RAISE EXCEPTION USING ERRCODE='P1002',MESSAGE='Remise déjà effectuée.'; END IF;
    RETURN result;
 END IF;
 IF due+fee<>agreed THEN RAISE EXCEPTION USING ERRCODE='P1002',MESSAGE='Vérifier le port dû et le magasinage avant remise.'; END IF;
 PERFORM 1 FROM cash_session WHERE id=shift AND closed_at IS NULL FOR UPDATE;
 IF NOT FOUND THEN RAISE EXCEPTION USING ERRCODE='P1002',MESSAGE='Caisse de remise fermée.'; END IF;
 INSERT INTO freight_handover(reference,session_id,document_suffix,collected,storage_xof) VALUES(ref,shift,suffix,due+fee,fee) RETURNING * INTO result;
 DELETE FROM freight_pickup_message WHERE reference=ref;
 RETURN result;
END $$;
COMMIT;
