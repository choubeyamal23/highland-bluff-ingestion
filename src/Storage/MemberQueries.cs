using System.Text.Json;
using Highland.Domain;
using Npgsql;

namespace Highland.Storage;

public sealed record CurrentMember(MemberState State, Guid VersionId, string? Manager, bool RoutingConflict, bool UnverifiedFeed)
{
    public CurrentCard Card => new(State.Card, VersionId, Manager, RoutingConflict, UnverifiedFeed);
}
public sealed record CurrentCard(MemberCard State, Guid VersionId, string? Manager, bool RoutingConflict, bool UnverifiedFeed)
{
    public string? PhoneBlock(DateTimeOffset now, Policy policy) =>
        State.PhoneBlock(now, policy) ?? (UnverifiedFeed ? "feed_unverified" : null);
}

public static class MemberQueries
{
    // A failed v2 page has no trustworthy member scope. Preserve the last list for review,
    // but check the feed gate in the same database snapshot as each contact decision.
    private const string Unverified = """
        EXISTS (SELECT FROM ingest_runs r WHERE r.tenant = @tenant AND r.projection_recovered_at IS NULL
            AND (r.status = 'running' OR r.error_code IN ('interrupted','projection_failed')))
        OR EXISTS (SELECT FROM quarantine q JOIN ingest_runs i USING (tenant, run_id)
            WHERE q.tenant = @tenant AND q.recovered_at IS NULL AND q.source_id IS NULL
                AND i.export_mode <> 'v1' AND q.feed <> 'claims'
                AND NOT (i.export_mode = 'v2' AND q.feed = 'metadata'))
        """;
    private const string Select = $"""
        SELECT v.body::text, m.version_id, m.manager, m.routing_conflict, {Unverified}
        FROM routed_members m JOIN member_versions v ON v.tenant = m.tenant AND v.version_id = m.version_id
        WHERE m.tenant = @tenant AND m.measure_year = @year

        """;

    private static CurrentMember Read(NpgsqlDataReader row) =>
        new(JsonSerializer.Deserialize<MemberState>(row.GetString(0))!, row.GetGuid(1),
            row.IsDBNull(2) ? null : row.GetString(2), row.GetBoolean(3), row.GetBoolean(4));

    public static async Task<CurrentMember?> FindAsync(TenantSession session, string id, CancellationToken ct)
    {
        var rows = await session.QueryAsync(Select + """
            AND m.member_id = (SELECT member_id FROM aliases
                WHERE tenant = @tenant AND measure_year = @year AND source_id = @id)
            """, Read, ct, ("id", id));
        return rows.SingleOrDefault();
    }

    public static Task<List<CurrentMember>> SearchAsync(TenantSession session, string term, string? after, int take,
        CancellationToken ct)
    {
        var prefix = term.ToUpperInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        return session.QueryAsync(Select + """
            AND (@after::text IS NULL OR m.member_id > @after)
            AND m.member_id IN (
                SELECT member_id FROM members WHERE tenant = @tenant AND measure_year = @year
                    AND (first_key LIKE @prefix OR last_key LIKE @prefix
                        OR (first_key || ' ' || last_key) LIKE @prefix OR phone_key = @phone)
                UNION
                SELECT member_id FROM aliases WHERE tenant = @tenant AND measure_year = @year
                    AND (source_id LIKE @prefix OR first_key LIKE @prefix OR last_key LIKE @prefix
                        OR (first_key || ' ' || last_key) LIKE @prefix))
            ORDER BY m.member_id ASC LIMIT @take
            """, Read, ct, ("after", after), ("prefix", prefix), ("phone", Canonical.Phone(term)), ("take", take));
    }

    public static Task<List<CurrentCard>> WorklistAsync(TenantSession session, string? manager, bool? unassigned,
        string? language, int? score, string? after, int take, CancellationToken ct)
    {
        // Fixed fragments keep generic prepared plans indexable even for empty or very sparse teams.
        var byLanguage = language is null ? "" : "AND language = @language";
        var seek = after is null ? "" : "AND (-score, member_id) > (-@score::smallint, @after)";
        string Route(string column) => manager is not null ? $"upper({column}) = upper(@manager)"
            : unassigned is true ? $"upper({column}) IS NULL" : unassigned is false ? $"{column} IS NOT NULL" : "true";
        return session.QueryAsync($"""
            WITH eligible AS NOT MATERIALIZED (
                SELECT -score AS priority, member_id, version_id, base_manager,
                    CASE WHEN worklist_version = version_id THEN worklist_json END AS worklist_json FROM members
                WHERE tenant = @tenant AND measure_year = @year AND listed
                    {byLanguage} {seek}
            ), overrides AS MATERIALIZED (
                SELECT member_id, manager, routing_conflict FROM active_coverage
                WHERE tenant = @tenant AND measure_year = @year
            ), candidates AS (
                (SELECT priority, member_id, version_id, base_manager AS manager, false AS routing_conflict, worklist_json
                 FROM eligible WHERE member_id NOT IN (SELECT member_id FROM overrides)
                    AND {Route("base_manager")}
                 ORDER BY priority, member_id LIMIT @take)
                UNION ALL
                (SELECT e.priority, e.member_id, e.version_id, o.manager, o.routing_conflict, e.worklist_json
                 FROM overrides o JOIN eligible e ON e.member_id = o.member_id
                 WHERE {Route("o.manager")}
                 ORDER BY e.priority, e.member_id LIMIT @take)
            )
            SELECT worklist_json, version_id, manager, routing_conflict,
                CASE WHEN worklist_json IS NULL THEN (
                    SELECT body::text FROM member_versions v
                    WHERE v.tenant = @tenant AND v.version_id = candidates.version_id
                ) END AS legacy_body, {Unverified}
            FROM candidates
            ORDER BY priority, member_id LIMIT @take
            """, r => new CurrentCard(r.IsDBNull(0) ? JsonSerializer.Deserialize<MemberState>(r.GetString(4))!.Card
                : JsonSerializer.Deserialize<MemberCard>(r.GetString(0))!, r.GetGuid(1),
                r.IsDBNull(2) ? null : r.GetString(2), r.GetBoolean(3), r.GetBoolean(5)),
            ct, ("manager", manager), ("language", language), ("after", after), ("score", score), ("take", take));
    }
}
