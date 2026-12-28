using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;
using Npgsql;

namespace Highland.Storage;

public sealed class Projection(Policy policy)
{
    private sealed record Previous(string MemberId, string Fingerprint, string[] Aliases);

    public async Task<int> RefreshAsync(TenantSession session, CancellationToken ct)
    {
        var data = await LoadAsync(session, ct);
        var previous = await session.QueryAsync("""
            SELECT m.member_id, m.fingerprint, array_agg(a.source_id ORDER BY a.source_id)
            FROM members m JOIN aliases a USING (tenant, measure_year, member_id)
            WHERE m.tenant = @tenant AND m.measure_year = @year
            GROUP BY m.member_id, m.fingerprint
            """, r => new Previous(r.GetString(0), r.GetString(1), r.GetFieldValue<string[]>(2)), ct);
        var groups = Identity.Resolve(policy, data.Members, data.Decisions).ToArray();
        var byAlias = groups.SelectMany(g => g.Aliases.Select(a => (Id: a, Group: g))).ToDictionary(p => p.Id, p => p.Group);
        foreach (var old in previous.Where(p => p.Aliases.Length > 1))
        {
            if (old.Aliases.All(a => byAlias[a] == byAlias[old.MemberId]))
                continue;
            // Separating aliases can remove a prior safety signal. Never silently resume contact.
            var reference = Guid.NewGuid();
            await session.ExecuteAsync("""
                INSERT INTO separations (tenant, source_id, reference)
                SELECT @tenant, unnest(@ids), @ref
                ON CONFLICT (tenant, source_id) DO UPDATE SET reference = EXCLUDED.reference
                """, ct, ("ids", old.Aliases), ("ref", reference));
            foreach (var alias in old.Aliases)
                data.Separations[alias] = reference;
            await session.AuditAsync("separate", reference, "safety_hold", ct);
        }

        var members = Reconciliation.Build(policy, data, groups);
        var prior = previous.ToDictionary(p => p.MemberId, p => p.Fingerprint);
        var retired = prior.Keys.Except(members.Select(m => m.MemberId)).ToArray();
        var changed = members.Select(m => (Member: m, Hash: Canonical.Fingerprint(m)))
            .Where(p => p.Hash != prior.GetValueOrDefault(p.Member.MemberId)).ToArray();
        if (retired.Length > 0 || changed.Length > 0)
            await SaveAsync(session, retired, changed, ct);
        // A non-winning alias name can change without altering the golden display fields.
        await IndexNamesAsync(session, data.Members, ct);
        return retired.Length + changed.Length;
    }

    private static async Task SaveAsync(TenantSession session, string[] retired,
        (MemberState Member, string Hash)[] changed, CancellationToken ct)
    {
        // Follow aliases across merges/splits before retired golden IDs cascade-delete old cases.
        var prior = await session.QueryAsync("""
            SELECT a.source_id, r.reason, r.opened_at
            FROM reviews r JOIN aliases a USING (tenant, measure_year, member_id)
            WHERE r.tenant = @tenant AND r.measure_year = @year AND a.source_id = ANY(@ids)
            """, r => (Alias: r.GetString(0), Reason: r.GetString(1), Opened: r.GetFieldValue<DateTimeOffset>(2)),
            ct, ("ids", changed.SelectMany(p => p.Member.Aliases).ToArray()));
        var byAlias = prior.ToLookup(r => r.Alias);
        await session.ExecuteAsync("""
            DELETE FROM members WHERE tenant = @tenant AND measure_year = @year AND member_id = ANY(@retired);
            DELETE FROM aliases WHERE tenant = @tenant AND measure_year = @year AND member_id = ANY(@changed);
            """, ct, ("retired", retired), ("changed", changed.Select(p => p.Member.MemberId).ToArray()));

        var updates = changed.Select(p => new
        {
            id = p.Member.MemberId,
            version = Guid.NewGuid(),
            hash = p.Hash,
            state = p.Member,
            card = JsonSerializer.Serialize(p.Member.Card),
            score = p.Member.Score,
            listed = p.Member.Listed,
            manager = p.Member.CareManager,
            language = p.Member.PreferredLanguage,
            consent = p.Member.Consent?.ToString(),
            enrollment = p.Member.Enrollment?.ToString(),
            holds = p.Member.Holds,
            reviews = p.Member.ReviewReasons,
            opened = p.Member.Aliases.SelectMany(a => byAlias[a]).GroupBy(r => r.Reason)
                .ToDictionary(g => g.Key, g => g.Min(r => r.Opened)),
            first_key = p.Member.FirstName?.ToUpperInvariant(),
            last_key = p.Member.LastName?.ToUpperInvariant(),
            phone_key = Canonical.Phone(p.Member.Phone)
        }).ToArray();
        await session.ExecuteAsync(Save, ct, ("records", JsonSerializer.Serialize(updates)),
            ("versions", updates.Select(u => u.version).ToArray()));
    }

    private static Task IndexNamesAsync(TenantSession session, IEnumerable<MemberFact> facts, CancellationToken ct)
    {
        var names = facts.GroupBy(f => f.MemberId).Select(g =>
        {
            var profile = new MemberMerge(g);
            return new { id = g.Key, first_key = profile.FirstName?.ToUpperInvariant(),
                last_key = profile.LastName?.ToUpperInvariant() };
        });
        return session.ExecuteAsync("""
            UPDATE aliases a SET first_key = n.first_key, last_key = n.last_key
            FROM jsonb_to_recordset(@names::jsonb) AS n(id text, first_key text, last_key text)
            WHERE a.tenant = @tenant AND a.measure_year = @year AND a.source_id = n.id
                AND (a.first_key, a.last_key) IS DISTINCT FROM (n.first_key, n.last_key)
            """, ct, ("names", JsonSerializer.Serialize(names)));
    }

    internal static OutcomeFact ReadOutcome(NpgsqlDataReader r) =>
        new(r.GetString(0), new(r.GetFieldValue<DateTimeOffset>(1), Enum.Parse<Disposition>(r.GetString(2))),
            r.IsDBNull(3) ? null : r.GetString(3));

    private static async Task<RecordSet> LoadAsync(TenantSession session, CancellationToken ct)
    {
        var data = new RecordSet();
        var facts = await session.QueryAsync("""
            SELECT e.feed, e.body::text, e.feed = 'safety' AND NOT EXISTS (
                SELECT FROM evidence f WHERE f.tenant = e.tenant AND f.feed = 'members' AND f.source_id = e.source_id)
            FROM evidence e WHERE e.tenant = @tenant
            """, r => (Feed: r.GetString(0), Json: r.GetString(1), Withheld: r.GetBoolean(2)), ct);
        foreach (var fact in facts)
        {
            if (fact.Withheld)
            {
                if (JsonSerializer.Deserialize<MemberFact>(fact.Json)!.StopMatchKey is { } key)
                    data.UnverifiedStops.Add(key);
            }
            else if (fact.Feed is HighlandExport.Members or "safety")
                data.Members.Add(JsonSerializer.Deserialize<MemberFact>(fact.Json)!);
            else if (fact.Feed == "channel")
                data.PhoneStops.Add(JsonSerializer.Deserialize<PhoneStop>(fact.Json)!);
            else
                data.Claims.Add(JsonSerializer.Deserialize<ClaimFact>(fact.Json)!);
        }
        data.Outcomes.AddRange(await session.QueryAsync("""
            SELECT source_id, occurred_at, disposition, phone FROM outcomes WHERE tenant = @tenant
            """, ReadOutcome, ct));
        var choices = await session.QueryAsync("""
            SELECT left_id, right_id, linked FROM current_identity WHERE tenant = @tenant
            """, r => (Pair: new Pair(r.GetString(0), r.GetString(1)), Linked: r.GetBoolean(2)), ct);
        foreach (var choice in choices)
            data.Decisions[choice.Pair] = choice.Linked;
        var splits = await session.QueryAsync("SELECT source_id, reference FROM separations WHERE tenant = @tenant",
            r => (Alias: r.GetString(0), Reference: r.GetGuid(1)), ct);
        foreach (var split in splits)
            data.Separations[split.Alias] = split.Reference;
        data.Confirmations.UnionWith(await session.QueryAsync(
            "SELECT basis FROM safety_confirmations WHERE tenant = @tenant", r => r.GetString(0), ct));
        var problems = await session.QueryAsync("""
            SELECT DISTINCT feed, source_id FROM quarantine q JOIN ingest_runs i USING (tenant, run_id)
            WHERE q.tenant = @tenant AND recovered_at IS NULL
                AND (source_id IS NOT NULL OR i.export_mode = 'v1' OR feed = 'claims')
            """, r => (Feed: r.GetString(0), Alias: r.IsDBNull(1) ? null : r.GetString(1)), ct);
        foreach (var problem in problems)
        {
            if (problem.Alias is not null) data.HeldAliases.Add(problem.Alias);
            else if (problem.Feed is HighlandExport.Members or HighlandExport.MembersV2 or HighlandExport.Metadata)
                data.MemberFeedHold = true;
            else data.ClaimsFeedHold = true;
        }
        return data;
    }

    private const string Save = """
        WITH changes AS (
            SELECT * FROM jsonb_to_recordset(@records::jsonb) AS x(
                id text, version uuid, hash text, state jsonb, card text, score smallint, listed boolean,
                manager text, language text, consent text, enrollment text, holds text[], reviews text[],
                first_key text, last_key text, phone_key text)
        ), versions AS (
            INSERT INTO member_versions (tenant, measure_year, member_id, version_id, body)
            SELECT @tenant, @year, id, version, state FROM changes RETURNING version_id
        )
        INSERT INTO members (tenant, measure_year, member_id, version_id, fingerprint, score, listed,
            base_manager, language, consent, enrollment, holds, reviews, first_key, last_key, phone_key, worklist_json, worklist_version)
        SELECT @tenant, @year, id, version_id, hash, score, listed, manager, language, consent,
            enrollment, holds, reviews, first_key, last_key, phone_key, card, version_id
        FROM changes JOIN versions ON changes.version = versions.version_id
        ON CONFLICT (tenant, measure_year, member_id) DO UPDATE SET
            version_id = EXCLUDED.version_id, fingerprint = EXCLUDED.fingerprint,
            score = EXCLUDED.score, listed = EXCLUDED.listed, base_manager = EXCLUDED.base_manager,
            language = EXCLUDED.language, consent = EXCLUDED.consent, enrollment = EXCLUDED.enrollment,
            holds = EXCLUDED.holds, reviews = EXCLUDED.reviews, first_key = EXCLUDED.first_key,
            last_key = EXCLUDED.last_key, phone_key = EXCLUDED.phone_key,
            worklist_json = EXCLUDED.worklist_json, worklist_version = EXCLUDED.worklist_version;

        INSERT INTO aliases (tenant, measure_year, source_id, member_id)
        SELECT tenant, measure_year, jsonb_array_elements_text(body->'Aliases'), member_id
        FROM member_versions WHERE tenant = @tenant AND measure_year = @year AND version_id = ANY(@versions);

        INSERT INTO audit (tenant, actor, action, reference, result)
        SELECT tenant, @actor, 'project', version_id,
            CASE WHEN jsonb_array_length(body->'Aliases') > 1 THEN 'linked' ELSE 'single' END
        FROM member_versions WHERE tenant = @tenant AND measure_year = @year AND version_id = ANY(@versions);

        DELETE FROM reviews r USING members m
        WHERE r.tenant = @tenant AND r.measure_year = @year AND r.tenant = m.tenant
            AND r.measure_year = m.measure_year AND r.member_id = m.member_id
            AND m.version_id = ANY(@versions) AND NOT (r.reason = ANY(m.holds || m.reviews));
        INSERT INTO reviews AS active (tenant, measure_year, member_id, reason, safety, opened_at)
        SELECT tenant, measure_year, member_id, code, code = ANY(holds) OR code = 'consent_review',
            coalesce((x.opened->>code)::timestamptz, now())
        FROM members JOIN jsonb_to_recordset(@records::jsonb) AS x(id text, opened jsonb) ON member_id = x.id
        CROSS JOIN LATERAL unnest(holds || reviews) AS reason(code)
        WHERE tenant = @tenant AND measure_year = @year AND version_id = ANY(@versions)
        ON CONFLICT (tenant, measure_year, member_id, reason)
            DO UPDATE SET opened_at = least(active.opened_at, EXCLUDED.opened_at);
        """;
}
