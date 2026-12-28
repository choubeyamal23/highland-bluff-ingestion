ALTER TABLE ingest_runs ADD COLUMN replay_digest text, ADD COLUMN projection_recovered_at timestamptz;
CREATE INDEX unresolved_projection_runs ON ingest_runs (tenant)
    WHERE projection_recovered_at IS NULL AND (status = 'running' OR error_code IN ('interrupted', 'projection_failed'));
