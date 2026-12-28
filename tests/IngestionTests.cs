using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;
using Microsoft.Extensions.DependencyInjection;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string> BusinessDigestAsync(TestService app)
    {
        await using var cmd = app.Source.CreateCommand("""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(m ORDER BY tenant, measure_year, member_id) FROM members m),
                (SELECT jsonb_agg(a ORDER BY tenant, measure_year, source_id) FROM aliases a),
                (SELECT jsonb_agg(v ORDER BY tenant, version_id) FROM member_versions v),
                (SELECT jsonb_agg(e ORDER BY tenant, feed, fingerprint) FROM evidence e),
                (SELECT jsonb_agg(o ORDER BY tenant, entry_id) FROM outcomes o),
                (SELECT jsonb_agg(r ORDER BY tenant, measure_year, member_id, reason) FROM reviews r)
            )::text
            """);
        return Canonical.Fingerprint((string)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Whole_snapshot_and_page_replay_preserve_versions_aliases_and_business_state_across_restart()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        using var incomplete = await app.Client.PostAsJsonAsync("/ingest", new { page = 1 });
        Assert.Equal(HttpStatusCode.Conflict, incomplete.StatusCode);
        var first = await PostAsync(app.Client, "/ingest", new { });
        Assert.Equal(115, first.GetProperty("new_member_facts").GetInt32());
        Assert.Equal(8, first.GetProperty("new_claim_facts").GetInt32());
        Assert.Equal(112, first.GetProperty("changed").GetInt32());
        var baseline = await BusinessDigestAsync(app);
        var page = await PostAsync(app.Client, "/ingest", new { page = 2 });
        Assert.Equal(50, page.GetProperty("duplicates").GetInt32());
        Assert.Equal(0, page.GetProperty("changed").GetInt32());
        Assert.Equal(baseline, await BusinessDigestAsync(app));

        await app.RestartAsync();
        await app.AuthorizeAsync();
        var replay = await PostAsync(app.Client, "/ingest", new { });
        Assert.Equal(123, replay.GetProperty("duplicates").GetInt32());
        Assert.Equal(0, replay.GetProperty("changed").GetInt32());
        Assert.Equal(baseline, await BusinessDigestAsync(app));
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
        var counts = status.GetProperty("counts");
        Assert.Equal(112, counts.GetProperty("golden").GetInt32());
        Assert.Equal(95, counts.GetProperty("listed").GetInt32());
        Assert.Equal(3, status.GetProperty("run_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("last_error").ValueKind);

        using var other = await app.SecondTenantAsync();
        var empty = await other.GetFromJsonAsync<JsonElement>("/admin/status");
        Assert.Equal(0, empty.GetProperty("run_count").GetInt32());
        Assert.Equal(0, empty.GetProperty("counts").GetProperty("golden").GetInt32());
        var independent = await PostAsync(other, "/ingest", new { });
        Assert.Equal(115, independent.GetProperty("new_member_facts").GetInt32());
    }

    [Fact]
    public async Task A_restriction_survives_a_broken_later_page_then_omission_and_reinstatement()
    {
        await CheckRetainedSafetyAsync(invalidRow: false, deceased: false);
        await CheckRetainedSafetyAsync(invalidRow: false, deceased: true);
    }

    [Fact]
    public async Task An_unrelated_row_error_cannot_discard_revocation_or_death()
    {
        await CheckRetainedSafetyAsync(invalidRow: true, deceased: false);
        await CheckRetainedSafetyAsync(invalidRow: true, deceased: true);
    }

    private async Task CheckRetainedSafetyAsync(bool invalidRow, bool deceased)
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var ingestion = app.Services.GetRequiredService<Ingestion>();
        var actor = new Caller(Access.Tenant, "practice");
        var a = MergeTests.Original;
        var b = a with { MemberId = "TEST-B", BirthYear = 1973 };
        await SeedAsync(app, a, b);
        var restricted = a with
        {
            Snapshot = a.Snapshot.AddDays(1), EffectiveAt = a.EffectiveAt.AddDays(1),
            Consent = deceased ? Consent.Granted : Consent.Revoked,
            Enrollment = deceased ? Enrollment.Deceased : Enrollment.Active,
            CareManager = "not-publishable"
        };
        var failure = invalidRow ? SnapshotOf(b) : SnapshotOf(restricted, b with { MemberId = "TEMP" });
        failure = failure with { Date = restricted.Snapshot };
        failure.Rejections.Add(invalidRow
            ? new(HighlandExport.Members, 1, 2, a.MemberId, "invalid_birth_year", JsonSerializer.SerializeToUtf8Bytes(new
            {
                mbr_id = " test-a ", birth_year = "bad", outreach_consent = deceased ? "granted" : "revoked",
                enrollment_status = deceased ? "deceased" : "active"
            }))
            : new(HighlandExport.Members, 2, 0, null, "page_discontinuity", []));
        await ingestion.ImportAsync(actor, failure, null, default);
        Assert.Equal(0, (await ingestion.ImportAsync(actor, failure, null, default)).Changed);
        var later = a with { Snapshot = a.Snapshot.AddDays(2), EffectiveAt = a.EffectiveAt.AddDays(2) };
        await ingestion.ImportAsync(actor, SnapshotOf(b) with { Date = later.Snapshot }, null, default);
        var lookup = new { member_id = a.MemberId };
        var row = await PostAsync(app.Client, "/members/lookup", lookup);
        Assert.Equal("team-a", row.GetProperty("care_manager").GetString());
        Assert.Equal(deceased ? "deceased" : "revoked",
            row.GetProperty(deceased ? "enrollment_status" : "outreach_consent").GetString());
        Assert.Equal(b.MemberId, Id(Assert.Single(await WorklistAsync(app.Client))));
        Assert.False((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
        await ingestion.ImportAsync(actor, SnapshotOf(later, b) with { Date = later.Snapshot }, null, default);
        var after = await PostAsync(app.Client, "/precontact", lookup);
        Assert.False(after.GetProperty("allowed").GetBoolean());
        Assert.Equal("safety_hold", after.GetProperty("reason").GetString());
        Assert.Equal(b.MemberId, Id(Assert.Single(await WorklistAsync(app.Client))));
    }

    [Fact]
    public async Task An_old_full_snapshot_or_a_newer_null_does_not_release_a_newer_safety_rejection()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var ingestion = app.Services.GetRequiredService<Ingestion>();
        var actor = new Caller(Access.Tenant, "practice");
        var original = MergeTests.Original;
        var before = SnapshotOf(original);
        var date = original.Snapshot.AddDays(1);
        await ingestion.ImportAsync(actor, before, null, default);
        var rejected = new Snapshot(date, 1, [],
            [new(HighlandExport.Members, 1, 1, original.MemberId, "invalid_consent",
                JsonSerializer.SerializeToUtf8Bytes(new { mbr_id = original.MemberId, outreach_consent = "invalid" }))]);
        await ingestion.ImportAsync(actor, rejected, null, default);
        Assert.Empty(await WorklistAsync(app.Client));
        await ingestion.ImportAsync(actor, before, null, default);
        var lookup = new { member_id = original.MemberId };
        var check = await PostAsync(app.Client, "/precontact", lookup);
        Assert.False(check.GetProperty("allowed").GetBoolean());
        Assert.Equal("safety_hold", check.GetProperty("reason").GetString());

        var corrected = original with { Snapshot = date, EffectiveAt = original.EffectiveAt.AddDays(1) };
        var incomplete = SnapshotOf(corrected with { Consent = null }) with { Date = date };
        await ingestion.ImportAsync(actor, incomplete, null, default);
        Assert.Empty(await WorklistAsync(app.Client));
        await ingestion.ImportAsync(actor, SnapshotOf(corrected) with { Date = date }, null, default);
        Assert.Single(await WorklistAsync(app.Client));
        Assert.True((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task Concurrent_imports_reject_busy_writers_without_duplicate_facts_or_cross_tenant_blocking()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        using var other = await app.SecondTenantAsync();
        var db = app.Services.GetRequiredService<Database>();
        await using (var session = await db.OpenAsync(new(Access.Tenant, "practice"), default))
        await using (var transaction = await session.BeginAsync(default))
        {
            await session.LockAsync(true, default);
            using var busy = await app.Client.PostAsJsonAsync("/ingest", new { });
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            var blocked = await busy.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ingest_busy", blocked.GetProperty("error").GetString());
            var independent = await PostAsync(other, "/ingest", new { });
            Assert.Equal(112, independent.GetProperty("changed").GetInt32());
        }
        var calls = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            using var response = await app.Client.PostAsJsonAsync("/ingest", new { });
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }));
        Assert.Equal(115, calls.Sum(r => r.GetProperty("new_member_facts").GetInt32()));
        Assert.Equal(8, calls.Sum(r => r.GetProperty("new_claim_facts").GetInt32()));
        Assert.Equal(112, calls.Sum(r => r.GetProperty("changed").GetInt32()));
        Assert.Equal(95, (await WorklistAsync(app.Client)).Count);
    }

    [Fact]
    public async Task Quarantine_is_scoped_replayable_and_an_incomplete_chain_does_not_destroy_known_good_records()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var ingestion = app.Services.GetRequiredService<Ingestion>();
        var actor = new Caller(Access.Tenant, "practice");
        var a = MergeTests.Original;
        var b = a with { MemberId = "TEST-B", BirthYear = 1981 };
        var healthy = SnapshotOf(a, b);
        await ingestion.ImportAsync(actor, healthy, null, default);
        var partial = SnapshotOf(b);
        partial.Rejections.Add(new(HighlandExport.Members, 1, 1, a.MemberId, "invalid_consent",
            JsonSerializer.SerializeToUtf8Bytes(new { mbr_id = a.MemberId, outreach_consent = "invalid" })));
        var result = await ingestion.ImportAsync(actor, partial, null, default);
        Assert.Equal("partial", result.Status);
        Assert.Equal(1, result.Changed);
        Assert.Equal(0, (await ingestion.ImportAsync(actor, partial, null, default)).Changed);
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
        Assert.Equal(1, status.GetProperty("counts").GetProperty("held").GetInt32());
        Assert.Equal(1, status.GetProperty("counts").GetProperty("listed").GetInt32());
        Assert.Equal(1, status.GetProperty("quarantine")[0].GetProperty("records").GetInt32());

        var broken = SnapshotOf(a with { MemberId = "TEST-C" });
        broken.Rejections.Add(new(HighlandExport.Members, 2, 0, null, "page_discontinuity", []));
        var failed = await ingestion.ImportAsync(actor, broken, null, default);
        Assert.Equal("failed", failed.Status);
        status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
        Assert.Equal(2, status.GetProperty("counts").GetProperty("golden").GetInt32());
        Assert.Equal(0, status.GetProperty("counts").GetProperty("listed").GetInt32());
        await ingestion.ImportAsync(actor, healthy, null, default);
        status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
        Assert.Equal(2, status.GetProperty("counts").GetProperty("listed").GetInt32());
        Assert.Equal(0, status.GetProperty("quarantine").GetArrayLength());
        Assert.Equal("page_discontinuity", status.GetProperty("last_error").GetProperty("code").GetString());
    }

    private static Snapshot SnapshotOf(params MemberFact[] facts) =>
        new(MergeTests.Day, 1, facts.Select((f, index) => new Evidence(HighlandExport.Members, 1, index + 1,
            f.MemberId, Canonical.Fingerprint(f), JsonSerializer.Serialize(f))).ToList(), []);
}
