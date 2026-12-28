CREATE TABLE review_sandboxes (
    sandbox_id uuid PRIMARY KEY,
    tenant text NOT NULL UNIQUE REFERENCES tenants,
    created_at timestamptz NOT NULL DEFAULT now(),
    expires_at timestamptz NOT NULL,
    CHECK (tenant = 'demo-' || replace(sandbox_id::text, '-', '')),
    CHECK (expires_at > created_at AND expires_at <= created_at + interval '15 minutes')
);
CREATE INDEX sandbox_expiry ON review_sandboxes (expires_at);
