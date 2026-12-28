CREATE VIEW current_identity AS
SELECT DISTINCT ON (tenant, left_id, right_id)
    tenant, left_id, right_id, linked, reference, recorded_at, actor
FROM identity_decisions
ORDER BY tenant, left_id, right_id, sequence DESC;

CREATE TABLE review_acknowledgments (
    tenant text NOT NULL,
    reference uuid NOT NULL,
    version_id uuid NOT NULL,
    reason text NOT NULL,
    actor text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant, reference),
    FOREIGN KEY (tenant, version_id) REFERENCES member_versions
);
