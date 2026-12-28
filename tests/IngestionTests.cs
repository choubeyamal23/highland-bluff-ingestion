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
    public async Task V1_canonical_overlap_updates_one_golden_and_only_two_new_keys_grow_the_count()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var actor = new Caller(Access.Tenant, "practice");
        var importer = app.Services.GetRequiredService<Ingestion>();
        var temp = Directory.CreateTempSubdirectory("highland-key-boundary");
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "metadata.json"), Path.Combine(temp.FullName, "metadata.json"));
            var feed = new FixtureFeed(temp.FullName);
            Task Write(string file, object value) =>
                File.WriteAllBytesAsync(Path.Combine(temp.FullName, file), JsonSerializer.SerializeToUtf8Bytes(value));
            async Task<IngestReport> Import(int? page = null) =>
                await importer.ImportAsync(actor, await feed.ReadAsync(default), page, default);
            async Task CheckCounts(int expected)
            {
                var status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
                var counts = status.GetProperty("counts");
                Assert.Equal(expected, counts.GetProperty("golden").GetInt32());
                Assert.Equal(expected, counts.GetProperty("source_ids").GetInt32());
                Assert.Equal(0, counts.GetProperty("unmatched_claims").GetInt32());
                await using var count = app.Source.CreateCommand("SELECT count(*) FROM aliases WHERE tenant = @tenant");
                count.Parameters.AddWithValue("tenant", actor.Tenant);
                Assert.Equal((long)expected, await count.ExecuteScalarAsync());
            }

            // No name, phone or birth year: only the canonical source key can join these events.
            var first = Enumerable.Range(1, 50).Select(n => new { mbr_id = $"KEY-{n:D3}", outreach_consent = "unknown", open_gaps = new[] { "CBP" } }).ToArray();
            const string date = "2026-02-01";
            await Write("members_page_1.json", new { snapshot_date = date, page = 1, page_size = 50, total_pages = 1, data = first });
            await Write("recent_claims.json", new { data = Array.Empty<object>() });
            Assert.Equal(50, (await Import()).Changed);
            await CheckCounts(50);

            first[0] = first[0] with { mbr_id = "  key-001 " };
            await Write("members_page_1.json", new
            {
                snapshot_date = date, page = 1, page_size = 50, total_pages = 2, next_page = "/v1/members?page=2", data = first
            });
            var change = new { mbr_id = " kEy-001  ", outreach_consent = "unknown", preferred_language = "vi", open_gaps = new[] { "GSD" } };
            Task SecondPage(params object[] data) =>
                Write("members_page_2.json", new { snapshot_date = date, page = 2, page_size = 50, total_pages = 2, data });
            await SecondPage(change);
            await Write("recent_claims.json", new
            {
                data = new[] { new { mbr_id = " Key-001 ", code = "cbp", service_date = date, received_date = date } }
            });
            var overlap = await Import();
            Assert.Equal(1, overlap.NewMemberFacts);
            Assert.Equal(1, overlap.Changed);
            await CheckCounts(50);
            var member = await PostAsync(app.Client, "/members/lookup", new { member_id = "  keY-001 " });
            Assert.Equal(1, member.GetProperty("aliases").GetArrayLength());
            Assert.Equal("vi", member.GetProperty("preferred_language").GetString());
            Assert.Equal(["GSD"], member.GetProperty("open_gaps").EnumerateArray().Select(g => g.GetString()));
            Assert.Equal(["CBP"], member.GetProperty("closed_gaps").EnumerateArray().Select(g => g.GetString()));

            await SecondPage(change, new { mbr_id = "KEY-051", outreach_consent = "unknown" },
                new { mbr_id = " key-052 ", outreach_consent = "unknown" });
            var mixed = await Import();
            Assert.Equal(2, mixed.NewMemberFacts);
            Assert.Equal(2, mixed.Changed);
            await CheckCounts(52);
            var stored = await BusinessDigestAsync(app);
            Assert.Equal(0, (await Import(2)).Changed);
            Assert.Equal(0, (await Import()).Changed);
            Assert.Equal(stored, await BusinessDigestAsync(app));
            await CheckCounts(52);
            using var other = await app.SecondTenantAsync();
            using var absent = await other.PostAsJsonAsync("/members/lookup", new { member_id = "KEY-001" });
            Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Whole_snapshot_and_page_replay_preserve_versions_aliases_and_business_state_across_restart()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        using var incomplete = await app.Client.PostAsJsonAsync("/ingest", new { page = 1 });
        Assert.Equal(HttpStatusCode.Conflict, incomplete.StatusCode);
        var first = await PostAsync(app.Client, "/ingest", new { version = "v1" });
        Assert.Equal(115, first.GetProperty("new_member_facts").GetInt32());
        Assert.Equal(8, first.GetProperty("new_claim_facts").GetInt32());
        Assert.Equal(112, first.GetProperty("changed").GetInt32());
        var member = (await WorklistAsync(app.Client)).First(m => m.GetProperty("phone_block").ValueKind == JsonValueKind.Null);
        var lookup = new { member_id = Id(member) };
        var receipt = await PostAsync(app.Client, "/outcomes", new
        {
            lookup.member_id, idempotency_key = Guid.NewGuid(), outcome = "no_answer", occurred_at = DateTimeOffset.UtcNow
        });
        var baseline = await BusinessDigestAsync(app);
        async Task VerifyReplay(object body, int duplicates)
        {
            var replay = await PostAsync(app.Client, "/ingest", body);
            Assert.Equal(duplicates, replay.GetProperty("duplicates").GetInt32());
            Assert.Equal(0, replay.GetProperty("new_member_facts").GetInt32());
            Assert.Equal(0, replay.GetProperty("new_claim_facts").GetInt32());
            Assert.Equal(0, replay.GetProperty("changed").GetInt32());
            Assert.Equal(baseline, await BusinessDigestAsync(app));
        }
        await VerifyReplay(new { page = 3 }, 15);
        await VerifyReplay(new { page = 1 }, 50);
        await VerifyReplay(new { page = 2 }, 50);
        await app.RestartAsync();
        await app.AuthorizeAsync();
        await VerifyReplay(new { version = "v1" }, 123);
        var history = (await PostAsync(app.Client, "/outcomes/history", lookup)).GetProperty("items");
        Assert.Equal(1, history.GetArrayLength());
        Assert.True(history[0].GetProperty("entry_id").GetGuid() == receipt.GetProperty("entry_id").GetGuid());
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
        var counts = status.GetProperty("counts");
        Assert.Equal(112, counts.GetProperty("golden").GetInt32());
        Assert.Equal(95, counts.GetProperty("listed").GetInt32());
        Assert.Equal(5, status.GetProperty("run_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("last_error").ValueKind);

        using var other = await app.SecondTenantAsync();
        var empty = await other.GetFromJsonAsync<JsonElement>("/admin/status");
        Assert.Equal(0, empty.GetProperty("run_count").GetInt32());
        Assert.Equal(0, empty.GetProperty("counts").GetProperty("golden").GetInt32());
        var independent = await PostAsync(other, "/ingest", new { version = "v1" });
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
        Assert.Equal(deceased ? "deceased" : "revoked", after.GetProperty("reason").GetString());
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
            await session.LockAsync(default);
            using var busy = await app.Client.PostAsJsonAsync("/ingest", new { });
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            var blocked = await busy.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ingest_busy", blocked.GetProperty("error").GetString());
            var independent = await PostAsync(other, "/ingest", new { });
            Assert.Equal(113, independent.GetProperty("changed").GetInt32());
        }
        var calls = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            using var response = await app.Client.PostAsJsonAsync("/ingest", new { });
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }));
        Assert.Equal(120, calls.Sum(r => r.GetProperty("new_member_facts").GetInt32()));
        Assert.Equal(8, calls.Sum(r => r.GetProperty("new_claim_facts").GetInt32()));
        Assert.Equal(113, calls.Sum(r => r.GetProperty("changed").GetInt32()));
        Assert.Equal(94, (await WorklistAsync(app.Client)).Count);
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
