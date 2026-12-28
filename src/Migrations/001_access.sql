CREATE TABLE tenants (
    tenant text PRIMARY KEY
);

INSERT INTO tenants VALUES ('highland-bluff');

CREATE TABLE access_tokens (
    digest bytea PRIMARY KEY,
    tenant text NOT NULL REFERENCES tenants,
    actor text NOT NULL,
    expires_at timestamptz NOT NULL
);
CREATE INDEX tokens_expiry ON access_tokens (expires_at);
