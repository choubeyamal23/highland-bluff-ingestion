-- Only the disposable benchmark database. Use the application's read schema and indexes.
CREATE TEMP TABLE batch ON COMMIT DROP AS
SELECT n, 'LOAD-' || lpad(n::text, 7, '0') AS id, gen_random_uuid() AS version,
    'unit-' || (n % @managers)::text AS manager,
    CASE WHEN n % 29 = 0 THEN 'zh' WHEN n % 31 = 0 THEN 'vi'
         WHEN n % 4 = 0 THEN 'es' ELSE 'en' END AS language,
    CASE WHEN n % 101 < 36 THEN 0 WHEN n % 101 < 69 THEN 1 WHEN n % 101 < 85 THEN 2
         WHEN n % 101 < 99 THEN 3 WHEN n % 101 = 99 THEN 4 ELSE 5 END AS bucket
FROM generate_series(@lo, @hi) AS i(n);

INSERT INTO member_versions (tenant, version_id, measure_year, member_id, body)
SELECT @tenant, b.version, @year, b.id, t.state || jsonb_build_object(
    'MemberId', b.id, 'Aliases', ARRAY[b.id], 'CareManager', b.manager,
    'PreferredLanguage', b.language, 'RiskTier', 1 + b.n % 4, 'LastName', 'Synthetic' || b.n)
FROM batch b JOIN jsonb_to_recordset(@templates::jsonb) AS t(bucket int, state jsonb) USING (bucket);

INSERT INTO members (tenant, measure_year, member_id, version_id, fingerprint, score, listed,
    base_manager, language, consent, enrollment, holds, reviews, first_key, last_key, phone_key, worklist_json, worklist_version)
SELECT @tenant, @year, b.id, b.version, repeat(replace(b.version::text, '-', ''), 2), t.score, t.listed,
    b.manager, b.language, t.consent, t.enrollment, '{}', t.reviews, 'EXAMPLE', 'SYNTHETIC' || b.n, t.phone,
    (t.card || jsonb_build_object('MemberId', b.id, 'PreferredLanguage', b.language, 'LastName', 'Synthetic' || b.n))::text, b.version
FROM batch b JOIN jsonb_to_recordset(@templates::jsonb) AS t(bucket int, score smallint, listed boolean,
    consent text, enrollment text, reviews text[], phone text, card jsonb) USING (bucket);

-- Give the FK check real tenant/year selectivity before the first alias insert.
DO $seed$
BEGIN
    IF EXISTS (SELECT FROM batch WHERE n = 1) THEN
        ANALYZE members;
    END IF;
END $seed$;

INSERT INTO aliases (tenant, measure_year, source_id, member_id, first_key, last_key)
SELECT @tenant, @year, id, id, 'EXAMPLE', 'SYNTHETIC' || n FROM batch;

INSERT INTO coverage (tenant, reference, source_id, manager, starts_at, ends_at, actor)
SELECT @tenant, gen_random_uuid(), id, CASE WHEN n = 1 THEN 'sparse' ELSE 'unit-' || ((n + 1) % @managers)::text END,
    now() - interval '1 day', now() + interval '1 day', 'practice'
FROM batch WHERE n <= @managers;
