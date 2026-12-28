CREATE TABLE ingest_runs (
    tenant text NOT NULL REFERENCES tenants,
    run_id uuid NOT NULL,
    measure_year int NOT NULL,
    requested_page int,
    snapshot_date date,
    started_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    finished_at timestamptz,
    status text NOT NULL CHECK (status IN ('running', 'completed', 'partial', 'failed')),
    member_rows int NOT NULL DEFAULT 0,
    claim_rows int NOT NULL DEFAULT 0,
    new_members int NOT NULL DEFAULT 0,
    new_claims int NOT NULL DEFAULT 0,
    duplicates int NOT NULL DEFAULT 0,
    rejected int NOT NULL DEFAULT 0,
    changed int NOT NULL DEFAULT 0,
    error_code text,
    PRIMARY KEY (tenant, run_id)
);
CREATE INDEX recent_runs ON ingest_runs (tenant, started_at DESC);

CREATE TABLE evidence (
    tenant text NOT NULL,
    feed text NOT NULL CHECK (feed IN ('members', 'claims')),
    fingerprint text NOT NULL,
    source_id text NOT NULL,
    body jsonb NOT NULL,
    run_id uuid NOT NULL,
    page int NOT NULL,
    position int NOT NULL,
    PRIMARY KEY (tenant, feed, fingerprint),
    FOREIGN KEY (tenant, run_id) REFERENCES ingest_runs
);
CREATE INDEX evidence_by_alias ON evidence (tenant, source_id, feed);

CREATE TABLE quarantine (
    tenant text NOT NULL,
    feed text NOT NULL,
    fingerprint text NOT NULL,
    reference uuid NOT NULL DEFAULT gen_random_uuid(),
    source_id text,
    reason text NOT NULL,
    page int NOT NULL,
    position int NOT NULL,
    payload bytea NOT NULL,
    run_id uuid NOT NULL,
    first_seen timestamptz NOT NULL DEFAULT now(),
    last_seen timestamptz NOT NULL DEFAULT now(),
    recovered_at timestamptz,
    PRIMARY KEY (tenant, feed, fingerprint),
    FOREIGN KEY (tenant, run_id) REFERENCES ingest_runs
);
CREATE INDEX active_rejections ON quarantine (tenant, first_seen) WHERE recovered_at IS NULL;

CREATE TABLE member_versions (
    tenant text NOT NULL REFERENCES tenants,
    version_id uuid NOT NULL,
    measure_year int NOT NULL,
    member_id text NOT NULL,
    body jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant, version_id)
);

CREATE TABLE members (
    tenant text NOT NULL,
    measure_year int NOT NULL,
    member_id text COLLATE "C" NOT NULL,
    version_id uuid NOT NULL,
    fingerprint text NOT NULL,
    score smallint NOT NULL CHECK (score BETWEEN 0 AND 2),
    listed boolean NOT NULL,
    base_manager text,
    language text,
    consent text,
    enrollment text,
    holds text[] NOT NULL,
    reviews text[] NOT NULL,
    first_key text COLLATE "C",
    last_key text COLLATE "C",
    phone_key text,
    PRIMARY KEY (tenant, measure_year, member_id),
    FOREIGN KEY (tenant, version_id) REFERENCES member_versions,
    CHECK (NOT listed OR (score > 0 AND cardinality(holds) = 0
        AND consent IS DISTINCT FROM 'Revoked' AND enrollment IS DISTINCT FROM 'Deceased'))
);
CREATE INDEX worklist_rank ON members (tenant, measure_year, score DESC, member_id) WHERE listed;
CREATE INDEX manager_rank ON members (tenant, measure_year, base_manager, score DESC, member_id) WHERE listed;
CREATE INDEX language_rank ON members (tenant, measure_year, language, score DESC, member_id) WHERE listed;
CREATE INDEX first_search ON members (tenant, measure_year, first_key);
CREATE INDEX last_search ON members (tenant, measure_year, last_key);
CREATE INDEX phone_search ON members (tenant, measure_year, phone_key);

CREATE TABLE aliases (
    tenant text NOT NULL,
    measure_year int NOT NULL,
    source_id text COLLATE "C" NOT NULL,
    member_id text NOT NULL,
    PRIMARY KEY (tenant, measure_year, source_id),
    FOREIGN KEY (tenant, measure_year, member_id) REFERENCES members ON DELETE CASCADE
);
CREATE INDEX aliases_by_member ON aliases (tenant, measure_year, member_id);

CREATE TABLE outcomes (
    tenant text NOT NULL REFERENCES tenants,
    entry_id uuid NOT NULL,
    idempotency_key uuid NOT NULL,
    fingerprint text NOT NULL,
    source_id text NOT NULL,
    disposition text NOT NULL,
    occurred_at timestamptz NOT NULL,
    phone text,
    actor text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant, entry_id),
    UNIQUE (tenant, idempotency_key)
);
CREATE INDEX outcomes_by_alias ON outcomes (tenant, source_id, occurred_at DESC, entry_id);

CREATE TABLE identity_decisions (
    tenant text NOT NULL REFERENCES tenants,
    sequence bigint GENERATED ALWAYS AS IDENTITY,
    reference uuid NOT NULL,
    left_id text COLLATE "C" NOT NULL,
    right_id text COLLATE "C" NOT NULL,
    linked boolean NOT NULL,
    actor text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant, reference),
    CHECK (left_id < right_id)
);
CREATE INDEX latest_identity ON identity_decisions (tenant, left_id, right_id, sequence DESC);

CREATE TABLE separations (
    tenant text NOT NULL REFERENCES tenants,
    source_id text NOT NULL,
    reference uuid NOT NULL,
    PRIMARY KEY (tenant, source_id)
);
CREATE TABLE safety_confirmations (
    tenant text NOT NULL REFERENCES tenants,
    basis text NOT NULL,
    reference uuid NOT NULL,
    actor text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant, basis)
);
CREATE TABLE reviews (
    tenant text NOT NULL,
    measure_year int NOT NULL,
    member_id text NOT NULL,
    reason text NOT NULL,
    safety boolean NOT NULL,
    opened_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant, measure_year, member_id, reason),
    FOREIGN KEY (tenant, measure_year, member_id) REFERENCES members ON DELETE CASCADE
);
CREATE INDEX oldest_reviews ON reviews (tenant, measure_year, safety DESC, opened_at);

CREATE TABLE coverage (
    tenant text NOT NULL REFERENCES tenants,
    reference uuid NOT NULL,
    source_id text NOT NULL,
    manager text NOT NULL,
    starts_at timestamptz NOT NULL,
    ends_at timestamptz NOT NULL,
    actor text NOT NULL,
    PRIMARY KEY (tenant, reference),
    CHECK (starts_at < ends_at)
);
CREATE INDEX coverage_by_alias ON coverage (tenant, source_id, starts_at, ends_at);

CREATE VIEW routed_members AS
SELECT m.*,
    CASE WHEN c.managers > 1 THEN NULL ELSE coalesce(c.manager, m.base_manager) END AS manager,
    coalesce(c.managers > 1, false) AS routing_conflict
FROM members m LEFT JOIN (
    SELECT a.tenant, a.measure_year, a.member_id,
        count(DISTINCT c.manager) AS managers, min(c.manager) AS manager
    FROM coverage c JOIN aliases a ON a.tenant = c.tenant AND a.source_id = c.source_id
    WHERE c.starts_at <= statement_timestamp() AND c.ends_at > statement_timestamp()
    GROUP BY a.tenant, a.measure_year, a.member_id
) c USING (tenant, measure_year, member_id);

CREATE TABLE audit (
    tenant text NOT NULL REFERENCES tenants,
    sequence bigint GENERATED ALWAYS AS IDENTITY,
    actor text NOT NULL,
    action text NOT NULL,
    reference uuid NOT NULL,
    result text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant, sequence)
);
