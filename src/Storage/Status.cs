namespace Highland.Storage;

public static class Status
{
    public static async Task<string> ReadAsync(TenantSession session, CancellationToken ct)
    {
        var json = await session.ScalarAsync("""
            WITH history AS (
                SELECT run_id, requested_page, snapshot_date, status, started_at, finished_at,
                    member_rows, claim_rows, new_members AS new_member_facts, new_claims AS new_claim_facts,
                    duplicates, rejected, changed, error_code, projection_recovered_at, measure_year, export_mode AS version,
                    member_rows - v2_rows AS v1_rows, v2_rows, new_members - new_v2 AS new_v1_facts, new_v2 AS new_v2_facts
                FROM ingest_runs WHERE tenant = @tenant ORDER BY started_at DESC LIMIT 20
            ), totals AS (
                SELECT count(*) AS golden, count(*) FILTER (WHERE listed) AS listed,
                    count(*) FILTER (WHERE listed AND score = 2) AS score_2,
                    count(*) FILTER (WHERE listed AND score = 1) AS score_1,
                    count(*) FILTER (WHERE consent = 'Revoked') AS revoked,
                    count(*) FILTER (WHERE enrollment = 'Deceased') AS deceased,
                    count(*) FILTER (WHERE enrollment = 'Disenrolled') AS disenrolled,
                    count(*) FILTER (WHERE score = 0 AND consent IS DISTINCT FROM 'Revoked') AS non_revoked_gap_free,
                    count(*) FILTER (WHERE manager IS NULL) AS unassigned,
                    count(*) FILTER (WHERE cardinality(holds) > 0) AS held,
                    (SELECT count(DISTINCT member_id) FROM reviews
                        WHERE tenant = @tenant AND measure_year = @year) AS needing_review
                FROM routed_members WHERE tenant = @tenant AND measure_year = @year
            ), source AS (
                SELECT count(DISTINCT source_id) FILTER (WHERE feed = 'members') AS source_ids,
                    count(*) FILTER (WHERE feed = 'members') AS member_facts,
                    count(*) FILTER (WHERE feed = 'members' AND schema_version = 1) AS v1_member_facts,
                    count(*) FILTER (WHERE feed = 'members' AND schema_version = 2) AS v2_member_facts,
                    count(*) FILTER (WHERE feed IN ('safety', 'channel')) AS retained_restrictions,
                    count(*) FILTER (WHERE feed = 'claims') AS claim_facts,
                    count(*) FILTER (WHERE feed = 'claims' AND NOT EXISTS (
                        SELECT 1 FROM aliases a WHERE a.tenant = e.tenant AND a.measure_year = @year
                            AND a.source_id = e.source_id)) AS unmatched_claims
                FROM evidence e WHERE tenant = @tenant
            ), issues AS (
                SELECT feed, reason, count(*) AS records, min(first_seen) AS oldest
                FROM quarantine WHERE tenant = @tenant AND recovered_at IS NULL GROUP BY feed, reason
            )
            SELECT jsonb_build_object(
                'measure_year', @year,
                'runs', coalesce((SELECT jsonb_agg(history ORDER BY started_at DESC) FROM history), '[]'),
                'run_count', (SELECT count(*) FROM ingest_runs WHERE tenant = @tenant),
                'latest_full_snapshot', (SELECT max(snapshot_date) FROM ingest_runs
                    WHERE tenant = @tenant AND requested_page IS NULL AND status = 'completed'),
                'last_error', (SELECT jsonb_build_object('code', error_code, 'at', finished_at)
                    FROM ingest_runs WHERE tenant = @tenant AND error_code IS NOT NULL ORDER BY started_at DESC LIMIT 1),
                'counts', (SELECT to_jsonb(totals) FROM totals) || (SELECT to_jsonb(source) FROM source)
                    || jsonb_build_object('outcomes', (SELECT count(*) FROM outcomes WHERE tenant = @tenant)),
                'quarantine', coalesce((SELECT jsonb_agg(issues) FROM issues), '[]'),
                'reviews', (SELECT jsonb_build_object('safety', count(*) FILTER (WHERE safety),
                    'routine', count(*) FILTER (WHERE NOT safety), 'oldest', min(opened_at))
                    FROM reviews WHERE tenant = @tenant AND measure_year = @year)
            )::text
            """, ct);
        return (string)json!;
    }
}
