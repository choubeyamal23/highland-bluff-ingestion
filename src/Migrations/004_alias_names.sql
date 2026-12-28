ALTER TABLE aliases ADD COLUMN first_key text COLLATE "C", ADD COLUMN last_key text COLLATE "C";

-- Backfill existing deployments without changing version IDs or replaying business events.
WITH facts AS (
    SELECT tenant, source_id, body->>'FirstName' AS first_name, body->>'LastName' AS last_name,
        (body->>'EffectiveAt')::timestamptz AS at, fingerprint COLLATE "C" AS digest
    FROM evidence WHERE feed = 'members'
), names AS (
    SELECT tenant, source_id,
        (array_agg(first_name ORDER BY at DESC, digest) FILTER (WHERE first_name IS NOT NULL))[1] AS first_name,
        (array_agg(last_name ORDER BY at DESC, digest) FILTER (WHERE last_name IS NOT NULL))[1] AS last_name
    FROM facts GROUP BY tenant, source_id
)
UPDATE aliases a SET first_key = upper(n.first_name), last_key = upper(n.last_name)
FROM names n WHERE a.tenant = n.tenant AND a.source_id = n.source_id;

CREATE INDEX alias_first_search ON aliases (tenant, measure_year, first_key);
CREATE INDEX alias_last_search ON aliases (tenant, measure_year, last_key);
CREATE INDEX alias_full_search ON aliases (tenant, measure_year, (first_key || ' ' || last_key));
CREATE INDEX full_search ON members (tenant, measure_year, (first_key || ' ' || last_key));
