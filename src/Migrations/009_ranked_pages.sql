CREATE VIEW active_coverage AS
SELECT a.tenant, a.measure_year, a.member_id,
    CASE WHEN count(DISTINCT upper(c.manager)) = 1 THEN min(c.manager) END AS manager,
    count(DISTINCT upper(c.manager)) > 1 AS routing_conflict
FROM coverage c JOIN aliases a ON a.tenant = c.tenant AND a.source_id = c.source_id
WHERE c.starts_at <= statement_timestamp() AND c.ends_at > statement_timestamp()
GROUP BY a.tenant, a.measure_year, a.member_id;

CREATE OR REPLACE VIEW routed_members AS
SELECT m.*,
    CASE WHEN c.routing_conflict THEN NULL ELSE coalesce(c.manager, m.base_manager) END AS manager,
    coalesce(c.routing_conflict, false) AS routing_conflict
FROM members m LEFT JOIN active_coverage c USING (tenant, measure_year, member_id);

-- Backfill the compact read model without changing any historical revision.
ALTER TABLE members ADD COLUMN worklist_json text, ADD COLUMN worklist_version uuid;
UPDATE members m SET worklist_json = ((v.body - ARRAY['Sources', 'SafetyBasis', 'BirthYear', 'Aliases',
    'Phone', 'PossibleMatches', 'Gaps', 'RiskTier', 'Sex', 'CareManager'])
    || jsonb_build_object('ValidPhone', m.phone_key IS NOT NULL, 'OpenGaps', v.body#>'{Gaps,Open}'))::text,
    worklist_version = m.version_id
FROM member_versions v WHERE v.tenant = m.tenant AND v.version_id = m.version_id;

-- A single ascending tuple comparison can seek across both descending scores and ascending IDs.
DROP INDEX worklist_rank, manager_rank, language_rank;
CREATE INDEX worklist_rank ON members (tenant, measure_year, (-score), member_id)
    INCLUDE (base_manager, version_id) WHERE listed;
CREATE INDEX manager_rank ON members (tenant, measure_year, upper(base_manager), (-score), member_id)
    INCLUDE (base_manager, language, version_id) WHERE listed;
CREATE INDEX language_rank ON members (tenant, measure_year, language, (-score), member_id)
    INCLUDE (base_manager, version_id) WHERE listed;
