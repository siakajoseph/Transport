BEGIN;
ALTER TABLE company ADD COLUMN storage_revision bigint NOT NULL DEFAULT 0;
CREATE TABLE storage_rate_event (
 revision bigint PRIMARY KEY, at timestamptz NOT NULL DEFAULT clock_timestamp(),
 actor uuid NOT NULL REFERENCES company_admin, previous integer NOT NULL, rate integer NOT NULL
);
COMMIT;
