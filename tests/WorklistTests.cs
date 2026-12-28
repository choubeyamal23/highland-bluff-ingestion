using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Domain;
using Microsoft.Extensions.DependencyInjection;
using static Highland.Tests.MergeTests;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    private static Task<IngestReport> SeedAsync(TestService app, params MemberFact[] facts) =>
        app.Services.GetRequiredService<Ingestion>().ImportAsync(new(Access.Tenant, "practice"),
            SnapshotOf(facts), null, default);

    private static async Task<List<JsonElement>> WorklistAsync(HttpClient client, string? manager = null,
        string? language = null, int limit = 50)
    {
        List<JsonElement> rows = [];
        JsonElement? after = null;
        for (var i = 0; i < 200; i++)
        {
            var response = await PostAsync(client, "/worklist", new { care_manager = manager, language, limit, after });
            var page = response.GetProperty("items");
            Assert.InRange(page.GetArrayLength(), 0, limit);
            rows.AddRange(page.EnumerateArray());
            after = response.GetProperty("next");
            if (after.Value.ValueKind == JsonValueKind.Null)
                return rows;
            Assert.Equal(limit, page.GetArrayLength());
        }
        throw new InvalidOperationException("cursor_not_advancing");
    }

    private static string Id(JsonElement member) => member.GetProperty("member_id").GetString()!;

    [Fact]
    public async Task Ranking_is_gap_first_then_stable_id_across_page_edges_after_filtering_and_claims()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var facts = Enumerable.Range(0, 60).Select(i => Original with
        {
            MemberId = $"CASE-{i:D3}",
            FirstName = $"Unit{i}",
            CareManager = i == 59 ? null : i % 2 == 0 ? "team-a" : "team-b",
            PreferredLanguage = i % 3 == 0 ? "vi" : "en",
            RiskTier = i == 0 ? 4 : 1,
            Gaps = i == 0 ? ["CBP"] : ["CBP", "GSD"],
            Enrollment = i == 56 ? Enrollment.Deceased : Enrollment.Pending,
            Consent = i == 57 ? Consent.Revoked : Consent.Granted
        }).Reverse().ToArray();
        var snapshot = SnapshotOf(facts);
        var claim = Claim with { MemberId = "CASE-001" };
        snapshot.Facts.Add(new(Feeds.HighlandExport.Claims, 1, 1, claim.MemberId,
            Canonical.Fingerprint(claim), JsonSerializer.Serialize(claim)));
        await app.Services.GetRequiredService<Ingestion>().ImportAsync(new(Access.Tenant, "practice"), snapshot, null, default);
        var rows = await WorklistAsync(app.Client);
        var expected = Enumerable.Range(2, 54).Concat([58, 59, 0, 1]).ToArray();
        Assert.Equal(expected.Select(n => $"CASE-{n:D3}"), rows.Select(Id));
        Assert.Equal(2, rows[0].GetProperty("score").GetInt32());
        Assert.Equal(1, rows[^1].GetProperty("score").GetInt32());
        Assert.True(rows[^3].GetProperty("unassigned").GetBoolean());

        var filtered = await WorklistAsync(app.Client, "team-a", "vi", 3);
        Assert.Equal(new[] { 6, 12, 18, 24, 30, 36, 42, 48, 54, 0 }.Select(n => $"CASE-{n:D3}"), filtered.Select(Id));
        Assert.All(filtered, item => Assert.True(item.GetProperty("language_support_required").GetBoolean()));
        var unassigned = await PostAsync(app.Client, "/worklist", new { unassigned = true });
        Assert.Equal("CASE-059", Id(Assert.Single(unassigned.GetProperty("items").EnumerateArray())));
        using var invalid = await app.Client.PostAsJsonAsync("/worklist", new { limit = 51 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Two_gaps_beat_high_risk_then_a_qualifying_claim_restores_the_id_tie_break()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var a = Original with { MemberId = "A", RiskTier = 4, Gaps = ["CBP"] };
        var b = Original with { MemberId = "B", RiskTier = 1, BirthYear = 1975, Gaps = ["CBP", "GSD"] };
        await SeedAsync(app, a, b);
        var before = await WorklistAsync(app.Client, a.CareManager);
        Assert.Equal(["B", "A"], before.Select(Id));
        Assert.Equal([2, 1], before.Select(m => m.GetProperty("score").GetInt32()));

        var batch = SnapshotOf(a, b);
        var claim = Claim with { MemberId = b.MemberId };
        batch.Facts.Add(new(Feeds.HighlandExport.Claims, 1, 1, b.MemberId, Canonical.Fingerprint(claim), JsonSerializer.Serialize(claim)));
        await app.Services.GetRequiredService<Ingestion>().ImportAsync(new(Access.Tenant, "practice"), batch, null, default);
        var after = await WorklistAsync(app.Client, a.CareManager);
        Assert.Equal(["A", "B"], after.Select(Id));
        Assert.Equal([1, 1], after.Select(m => m.GetProperty("score").GetInt32()));
    }

    [Fact]
    public async Task Real_agent_lists_partition_the_reconciled_snapshot_and_replay_is_stable()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        var all = await WorklistAsync(app.Client);
        Assert.Equal(95, all.Count);
        Assert.Equal(95, all.Select(Id).Distinct().Count());
        Assert.True(all.Take(40).All(m => m.GetProperty("score").GetInt32() == 2));
        Assert.True(all.Skip(40).All(m => m.GetProperty("score").GetInt32() == 1));
        Assert.True(all.All(m => m.GetProperty("outreach_consent").GetString() != "revoked"
            && m.GetProperty("enrollment_status").GetString() != "deceased"));
        var managers = await app.Client.GetFromJsonAsync<JsonElement>("/managers");
        var total = 0;
        foreach (var entry in managers.EnumerateArray())
        {
            var manager = entry.GetProperty("care_manager").GetString();
            var subset = await WorklistAsync(app.Client, manager, limit: 4);
            Assert.True(subset.Select(Id).SequenceEqual(all.Where(r =>
                r.GetProperty("care_manager").GetString() == manager).Select(Id)));
            total += subset.Count;
        }
        Assert.Equal(all.Count, total);
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        Assert.Equal(Canonical.Fingerprint(all), Canonical.Fingerprint(await WorklistAsync(app.Client, limit: 7)));
    }

    [Fact]
    public async Task All_linked_source_names_find_their_golden_record_once()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await PostAsync(app.Client, "/ingest", new { });
        await using var cmd = app.Source.CreateCommand("""
            SELECT e.body->>'FirstName', e.body->>'LastName', a.member_id
            FROM evidence e JOIN aliases a USING (tenant, source_id)
            WHERE e.feed = 'members' AND EXISTS (SELECT 1 FROM aliases b WHERE b.tenant = a.tenant
                AND b.measure_year = a.measure_year AND b.member_id = a.member_id AND b.source_id <> a.source_id)
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        var variants = 0;
        while (await reader.ReadAsync())
        {
            var term = reader.GetString(0) + " " + reader.GetString(1);
            var search = await PostAsync(app.Client, "/members/search", new { term });
            Assert.Equal(1, search.GetProperty("items").EnumerateArray().Count(m => Id(m) == reader.GetString(2)));
            variants++;
        }
        Assert.Equal(6, variants);
    }

    [Fact]
    public async Task Alias_search_follows_separation_and_only_the_current_phone_is_searchable()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var a = Original with { FirstName = "Robert" };
        var b = Original with { FirstName = "Bob", MemberId = "TEST-B" };
        await SeedAsync(app, a, b);
        async Task<string[]> Matches(string term)
        {
            var search = await PostAsync(app.Client, "/members/search", new { term });
            return search.GetProperty("items").EnumerateArray().Select(Id).ToArray();
        }
        Assert.Equal(["TEST-A"], await Matches("Bob Test"));
        Assert.Equal(["TEST-A"], await Matches("robert test"));
        Assert.Equal(["TEST-A"], await Matches("Test"));
        var before = await PostAsync(app.Client, "/members/lookup", new { member_id = a.MemberId });
        var version = before.GetProperty("version_id");
        await PostAsync(app.Client, "/admin/identity", new
        {
            member_id = a.MemberId, other_id = b.MemberId, version_id = version, other_version_id = version,
            decision = "separate"
        });
        await SeedAsync(app, a with { EffectiveAt = At.AddDays(1), FirstName = "Updated", Phone = "2025550101" });
        Assert.Equal(["TEST-B"], await Matches("Bob Test"));
        Assert.Empty(await Matches("Robert Test"));
        Assert.Equal(["TEST-A"], await Matches("Updated"));
        Assert.Equal(["TEST-B"], await Matches("2025550100"));
        using var other = await app.SecondTenantAsync();
        var hidden = await PostAsync(other, "/members/search", new { term = "Bob Test" });
        Assert.Equal(0, hidden.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Legacy_projection_inserts_and_updates_never_serve_a_missing_or_stale_card()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original);
        await using var legacy = app.Source.CreateCommand("""
            INSERT INTO member_versions (tenant, version_id, measure_year, member_id, body)
            SELECT tenant, @next, measure_year, member_id, body || '{"PreferredLanguage":"vi"}'::jsonb
            FROM member_versions WHERE tenant = @tenant;
            UPDATE members SET version_id = @next, language = 'vi' WHERE tenant = @tenant;
            """);
        legacy.Parameters.AddWithValue("tenant", Access.Tenant);
        legacy.Parameters.AddWithValue("next", Guid.NewGuid());
        await legacy.ExecuteNonQueryAsync();
        var updated = Assert.Single(await WorklistAsync(app.Client));
        Assert.Equal("vi", updated.GetProperty("preferred_language").GetString());

        legacy.CommandText = """
            DELETE FROM members WHERE tenant = @tenant;
            INSERT INTO members (tenant, measure_year, member_id, version_id, fingerprint, score, listed, holds, reviews)
            SELECT tenant, measure_year, member_id, version_id, 'legacy', 2, true, '{}', '{}'
            FROM member_versions WHERE tenant = @tenant AND version_id = @next;
            """;
        await legacy.ExecuteNonQueryAsync();
        var inserted = Assert.Single(await WorklistAsync(app.Client));
        Assert.Equal("vi", inserted.GetProperty("preferred_language").GetString());
    }

    [Fact]
    public async Task Manager_case_variants_form_one_partition_across_base_and_override_assignments()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original, Original with { MemberId = "TEST-B", BirthYear = 1979, CareManager = "Team-A" },
            Original with { MemberId = "TEST-C", BirthYear = 1978, CareManager = "backup" });
        await PostAsync(app.Client, "/admin/coverage", new
        {
            member_id = "TEST-C", care_manager = "TEAM-A",
            starts_at = DateTimeOffset.UtcNow.AddHours(-1), ends_at = DateTimeOffset.UtcNow.AddHours(1)
        });
        var groups = await app.Client.GetFromJsonAsync<JsonElement>("/managers");
        Assert.Equal(1, groups.GetArrayLength());
        Assert.Equal(3, groups[0].GetProperty("listed").GetInt32());
        var matches = await WorklistAsync(app.Client, "tEaM-a", limit: 1);
        Assert.Equal(["TEST-A", "TEST-B", "TEST-C"], matches.Select(Id));
        Assert.Empty(await WorklistAsync(app.Client, "backup"));
    }

    [Fact]
    public async Task Equal_time_assignment_conflicts_stay_listed_but_unassigned_until_covered_or_resolved()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var alias = Original with { MemberId = "TEST-B", CareManager = "team-b" };
        await SeedAsync(app, alias, Original);
        var member = Assert.Single(await WorklistAsync(app.Client));
        Assert.True(member.GetProperty("routing_conflict").GetBoolean());
        Assert.True(member.GetProperty("unassigned").GetBoolean());
        Assert.Equal(JsonValueKind.Null, member.GetProperty("care_manager").ValueKind);
        Assert.Empty(await WorklistAsync(app.Client, "team-a"));
        Assert.Empty(await WorklistAsync(app.Client, "team-b"));
        var reviews = (await PostAsync(app.Client, "/admin/reviews", new { })).GetProperty("items");
        Assert.Equal("base_routing_conflict", reviews[0].GetProperty("reason").GetString());
        Assert.Equal(0, (await SeedAsync(app, Original, alias)).Changed);

        var now = DateTimeOffset.UtcNow;
        await PostAsync(app.Client, "/admin/coverage", new
        {
            member_id = alias.MemberId, care_manager = "cover", starts_at = now.AddHours(-1), ends_at = now.AddHours(1)
        });
        var covered = Assert.Single(await WorklistAsync(app.Client, "cover"));
        Assert.False(covered.GetProperty("routing_conflict").GetBoolean());
        Assert.False(covered.GetProperty("unassigned").GetBoolean());
        await SeedAsync(app, alias with { EffectiveAt = At.AddDays(1), CareManager = "resolved" });
        var resolved = await PostAsync(app.Client, "/members/lookup", new { member_id = Original.MemberId });
        Assert.Equal("resolved", resolved.GetProperty("base_care_manager").GetString());
        Assert.Equal("cover", resolved.GetProperty("care_manager").GetString());
        Assert.Equal(0, (await PostAsync(app.Client, "/admin/reviews", new { })).GetProperty("items").GetArrayLength());

        var second = Original with { MemberId = "TEST-C", BirthYear = 1971 };
        await SeedAsync(app, second, second with { MemberId = "TEST-D", CareManager = "TEAM-A" });
        var sameTeam = Assert.Single(await WorklistAsync(app.Client, "team-a"));
        Assert.False(sameTeam.GetProperty("routing_conflict").GetBoolean());
    }

    [Fact]
    public async Task Effective_coverage_routes_only_that_member_and_refuses_alias_overlaps()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original, Original with { MemberId = "TEST-B" },
            Original with { MemberId = "TEST-C", BirthYear = 1979 });
        var now = DateTimeOffset.UtcNow;
        var expired = new
        {
            member_id = "TEST-A", care_manager = "backup", starts_at = now.AddDays(-5), ends_at = now.AddDays(-1)
        };
        await PostAsync(app.Client, "/admin/coverage", expired);
        Assert.Equal(2, (await WorklistAsync(app.Client, "team-a")).Count);
        var active = expired with { member_id = "TEST-B", starts_at = expired.ends_at, ends_at = now.AddDays(1) };
        await PostAsync(app.Client, "/admin/coverage", active);
        Assert.Equal("TEST-A", Id(Assert.Single(await WorklistAsync(app.Client, "backup"))));
        Assert.Equal("TEST-C", Id(Assert.Single(await WorklistAsync(app.Client, "team-a"))));
        var member = await PostAsync(app.Client, "/members/lookup", new { member_id = "TEST-A" });
        Assert.Equal("backup", member.GetProperty("care_manager").GetString());
        Assert.Equal("team-a", member.GetProperty("base_care_manager").GetString());
        using var collision = await app.Client.PostAsJsonAsync("/admin/coverage", active with { member_id = "TEST-A" });
        Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
        using var other = await app.SecondTenantAsync();
        using var hidden = await other.PostAsJsonAsync("/admin/coverage", active);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Fact]
    public async Task Lookup_and_precontact_use_fresh_scoped_state_even_for_an_older_list()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original, Original with { MemberId = "TEST-B" });
        var alias = new { member_id = " test-b " };
        var member = await PostAsync(app.Client, "/members/lookup", alias);
        Assert.Equal("TEST-A", Id(member));
        Assert.Equal(2, member.GetProperty("aliases").GetArrayLength());
        var search = await PostAsync(app.Client, "/members/search", new { term = "test-b" });
        Assert.Equal(1, search.GetProperty("items").GetArrayLength());
        Assert.True((await PostAsync(app.Client, "/precontact", alias)).GetProperty("allowed").GetBoolean());
        var stale = new { member_id = "test-a", version_id = member.GetProperty("version_id") };
        await SeedAsync(app, Original with { Consent = Consent.Revoked, EffectiveAt = At.AddHours(1) });
        var check = await PostAsync(app.Client, "/precontact", stale);
        Assert.False(check.GetProperty("allowed").GetBoolean());
        Assert.Equal("revoked", check.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, check.GetProperty("phone").ValueKind);
        Assert.Empty(await WorklistAsync(app.Client));
        using var other = await app.SecondTenantAsync();
        using var hidden = await other.PostAsJsonAsync("/members/lookup", alias);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var spoof = await other.PostAsJsonAsync("/worklist", new { tenant = Access.Tenant });
        Assert.Equal(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.Empty(await WorklistAsync(other));
    }
}
