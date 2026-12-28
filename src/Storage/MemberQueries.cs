using System.Text.Json;
using Highland.Domain;
using Npgsql;

namespace Highland.Storage;

public sealed record CurrentMember(MemberState State, Guid VersionId, string? Manager, bool RoutingConflict);

public static class MemberQueries
{
    private const string Select = """
        SELECT v.body::text, m.version_id, m.manager, m.routing_conflict
        FROM routed_members m JOIN member_versions v ON v.tenant = m.tenant AND v.version_id = m.version_id
        WHERE m.tenant = @tenant AND m.measure_year = @year

        """;

    private static CurrentMember Read(NpgsqlDataReader row) =>
        new(JsonSerializer.Deserialize<MemberState>(row.GetString(0))!, row.GetGuid(1),
            row.IsDBNull(2) ? null : row.GetString(2), row.GetBoolean(3));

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

    public static Task<List<CurrentMember>> WorklistAsync(TenantSession session, string? manager, bool? unassigned,
        string? language, int? score, string? after, int take, CancellationToken ct) =>
        session.QueryAsync(Select + """
            AND m.listed
            AND (@manager::text IS NULL OR upper(m.manager) = @manager)
            AND (@unassigned::boolean IS NULL OR (m.manager IS NULL) = @unassigned)
            AND (@language::text IS NULL OR m.language = @language)
            AND (@after::text IS NULL OR m.score < @score OR (m.score = @score AND m.member_id > @after))
            ORDER BY m.score DESC, m.member_id ASC LIMIT @take
            """, Read, ct, ("manager", manager?.ToUpperInvariant()), ("unassigned", unassigned), ("language", language),
            ("after", after), ("score", score), ("take", take));
}
