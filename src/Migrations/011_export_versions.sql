-- Existing rows came from the v1 export. Keep the tenant/feed/content uniqueness key.
ALTER TABLE evidence ADD COLUMN schema_version smallint NOT NULL DEFAULT 1
    CHECK (schema_version IN (1, 2));
ALTER TABLE ingest_runs
    ADD COLUMN export_mode text NOT NULL DEFAULT 'v1' CHECK (export_mode IN ('v1', 'v2', 'both')),
    ADD COLUMN v2_rows int NOT NULL DEFAULT 0,
    ADD COLUMN new_v2 int NOT NULL DEFAULT 0;
ALTER TABLE quarantine ADD COLUMN rejected_at timestamptz;
ALTER TABLE members ADD CONSTRAINT listed_requires_enrollment_eligibility
    CHECK (NOT listed OR enrollment IS DISTINCT FROM 'Disenrolled');
