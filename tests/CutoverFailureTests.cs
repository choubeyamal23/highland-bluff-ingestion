using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Feeds;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    private sealed class CutoverSource : IExportTransport
    {
        private readonly FileExportTransport bundled = new(Path.Combine(AppContext.BaseDirectory, "fixtures"));
        public List<string> Reads { get; } = [];
        public byte[]? V2 { get; set; }
        public byte[]? V1 { get; set; }
        public string? Misroute { get; set; }
        public bool MissingDictionary { get; set; }

        public Task<byte[]> ReadAsync(string feed, int page, CancellationToken ct)
        {
            Reads.Add(feed);
            if (feed == Misroute) return Task.FromResult(V2!);
            if (feed == HighlandExport.Metadata && MissingDictionary)
                throw new FileNotFoundException();
            if (feed == HighlandExport.Members && V1 is not null)
                return Task.FromResult(V1);
            return feed == HighlandExport.MembersV2 && V2 is not null
                ? Task.FromResult(V2) : bundled.ReadAsync(feed, page, ct);
        }

        public void SetRows(params object[] rows) => V2 = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version = 2, page = 1, total_pages = 1, data = rows
        });
    }

    [Fact]
    public async Task Unidentified_rejection_cannot_be_replaced_by_another_member_at_the_same_position()
    {
        var source = new CutoverSource();
        await using var app = await pg.CreateAsync(operatorSource: source);
        await app.AuthorizeAsync();
        await SeedAsync(app, MergeTests.Original);
        var row = new { member_id = "", consent = new { outreach = "GRANTED" }, status = "ACTIVE", source_updated_at = "2026-12-23T00:00:00Z" };
        source.SetRows(row);
        using var failed = await app.Client.PostAsJsonAsync("/ingest", new { version = "v2" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        source.SetRows(row with { member_id = "OTHER" });
        await PostAsync(app.Client, "/ingest", new { version = "v2" });
        var check = await PostAsync(app.Client, "/precontact", new { member_id = MergeTests.Original.MemberId });
        Assert.False(check.GetProperty("allowed").GetBoolean());
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("claims")]
    public async Task Misrouted_member_stops_survive_clean_resource_replay(string resource)
    {
        var source = new CutoverSource { Misroute = resource };
        await using var app = await pg.CreateAsync(operatorSource: source);
        await app.AuthorizeAsync();
        await SeedAsync(app, MergeTests.Original);
        source.SetRows(new { member_id = " test-a ", consent = new { outreach = "DENIED" }, status = "DECEASED",
            source_updated_at = "2026-12-22T00:00:00Z" });
        using var failed = await app.Client.PostAsJsonAsync("/ingest", new { version = "v1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        source.Misroute = null;
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        var member = await PostAsync(app.Client, "/members/lookup", new { member_id = "TEST-A" });
        Assert.Equal("revoked", member.GetProperty("outreach_consent").GetString());
        Assert.Equal("deceased", member.GetProperty("enrollment_status").GetString());
    }

    [Fact]
    public async Task Cutover_legacy_approval_cannot_authorize_a_historical_opt_out_on_paused_startup()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var a = MergeTests.Original;
        var b = a with { MemberId = "TEST-B", BirthYear = 1973 };
        var denied = a with { Consent = Domain.Consent.Revoked, EffectiveAt = a.EffectiveAt.AddDays(-1) };
        await SeedAsync(app, a, b);
        var other = new { member_id = b.MemberId };
        var stable = (await PostAsync(app.Client, "/members/lookup", other)).GetProperty("version_id").GetGuid();
        // Recreate a pre-cutover store: the approved projection says granted, but older evidence says revoked.
        await using var legacy = app.Source.CreateCommand("""
            INSERT INTO evidence (tenant, feed, fingerprint, source_id, body, run_id, page, position)
            SELECT tenant, 'members', @hash, @id, @fact::jsonb, run_id, 1, 1 FROM ingest_runs LIMIT 1;
            INSERT INTO safety_confirmations (tenant, basis, reference, actor)
            VALUES (@tenant, 'legacy_approval', gen_random_uuid(), 'safety_lead');
            DELETE FROM schema_migrations WHERE name = '012_absolute_stops';
            """);
        legacy.Parameters.AddWithValue("tenant", Access.Tenant);
        legacy.Parameters.AddWithValue("id", a.MemberId);
        legacy.Parameters.AddWithValue("fact", JsonSerializer.Serialize(denied));
        legacy.Parameters.AddWithValue("hash", Domain.Canonical.Fingerprint(denied));
        await legacy.ExecuteNonQueryAsync();
        app.IngestPaused = true;
        await app.RestartAsync();
        await app.AuthorizeAsync();
        var check = await PostAsync(app.Client, "/precontact", new { member_id = a.MemberId });
        Assert.Equal("revoked", check.GetProperty("reason").GetString());
        Assert.False(check.GetProperty("allowed").GetBoolean());
        Assert.Equal(b.MemberId, Id(Assert.Single(await WorklistAsync(app.Client))));
        Assert.Equal(stable, (await PostAsync(app.Client, "/members/lookup", other)).GetProperty("version_id").GetGuid());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cutover_mismatched_envelopes_retain_only_stops_through_clean_replay(bool v2OnV1)
    {
        var source = new CutoverSource();
        await using var app = await pg.CreateAsync(operatorSource: source);
        await app.AuthorizeAsync();
        var a = MergeTests.Original;
        var b = a with { MemberId = "TEST-B", BirthYear = 1973 };
        await SeedAsync(app, a, b);
        var v1 = JsonSerializer.SerializeToUtf8Bytes(new
        {
            page = 1, total_pages = 1, page_size = 50, snapshot_date = "2026-01-11",
            data = new[]
            {
                new { mbr_id = " test-a ", outreach_consent = "revoked", enrollment_status = "active", first_name = "Hidden" },
                new { mbr_id = "TEST-B", outreach_consent = "granted", enrollment_status = "deceased", first_name = "Hidden" }
            }
        });
        source.SetRows(new { member_id = " test-a ", source_updated_at = "2026-01-11T00:00:00Z",
                status = "ACTIVE", consent = new { outreach = "DENIED" }, name = new { given = "Hidden" } },
            new { member_id = "TEST-B", source_updated_at = "2026-01-11T00:00:00Z",
                status = "DECEASED", consent = new { outreach = "GRANTED" }, name = new { given = "Hidden" } });
        if (v2OnV1) source.V1 = source.V2;
        else source.V2 = v1;
        var selection = new { version = v2OnV1 ? "v1" : "v2" };
        using var failed = await app.Client.PostAsJsonAsync("/ingest", selection);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        source.V1 = null;
        source.V2 = null;
        await PostAsync(app.Client, "/ingest", selection);
        foreach (var (id, reason) in new[] { (a.MemberId, "revoked"), (b.MemberId, "deceased") })
        {
            var lookup = new { member_id = id };
            var member = await PostAsync(app.Client, "/members/lookup", lookup);
            Assert.Equal(a.FirstName, member.GetProperty("first_name").GetString());
            var check = await PostAsync(app.Client, "/precontact", lookup);
            Assert.Equal(reason, check.GetProperty("reason").GetString());
            Assert.False(member.GetProperty("listed").GetBoolean());
        }
    }

    [Fact]
    public async Task Cutover_failed_v2_page_keeps_committed_list_and_blocks_phone_until_verified_recovery()
    {
        var source = new CutoverSource();
        await using var app = await pg.CreateAsync(operatorSource: source);
        await app.AuthorizeAsync();
        await PostAsync(app.Client, "/ingest", new { });
        var before = await WorklistAsync(app.Client);
        var safe = before.First(m => m.GetProperty("phone_block").ValueKind == JsonValueKind.Null);
        var lookup = new { member_id = Id(safe) };
        app.V1Enabled = false;
        await app.RestartAsync();
        await app.AuthorizeAsync();
        source.Reads.Clear();
        source.V2 = "{"u8.ToArray();
        using var failure = await app.Client.PostAsJsonAsync("/ingest", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failure.StatusCode);
        var during = await WorklistAsync(app.Client);
        Assert.True(before.Select(Id).SequenceEqual(during.Select(Id)));
        Assert.True(before.Select(m => m.GetProperty("version_id").GetGuid())
            .SequenceEqual(during.Select(m => m.GetProperty("version_id").GetGuid())));
        var blocked = await PostAsync(app.Client, "/precontact", lookup);
        Assert.Equal("feed_unverified", blocked.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("phone").ValueKind);
        source.SetRows((await CorvanaTests.RowsAsync())[0]);
        await PostAsync(app.Client, "/ingest", new { });
        Assert.False((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
        source.V2 = null;
        var report = await PostAsync(app.Client, "/ingest", new { });
        Assert.Equal(0, report.GetProperty("changed").GetInt32());
        Assert.DoesNotContain(HighlandExport.Members, source.Reads);
        Assert.Contains(HighlandExport.Metadata, source.Reads);
        Assert.Contains(HighlandExport.Claims, source.Reads);
        Assert.True((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task Cutover_v1_missing_or_null_consent_cannot_reuse_a_prior_grant()
    {
        var source = new CutoverSource();
        await using var app = await pg.CreateAsync(operatorSource: source);
        await app.AuthorizeAsync();
        var a = MergeTests.Original;
        var b = a with { MemberId = "TEST-B", BirthYear = 1973 };
        await SeedAsync(app, a, b);
        source.V1 = JsonSerializer.SerializeToUtf8Bytes(new
        {
            snapshot_date = "2026-01-12", page = 1, total_pages = 1, page_size = 50,
            data = new object[] { new { mbr_id = a.MemberId }, new { mbr_id = b.MemberId, outreach_consent = (string?)null } }
        });
        using var response = await app.Client.PostAsJsonAsync("/ingest", new { version = "v1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rejected").GetInt32());
        foreach (var id in new[] { a.MemberId, b.MemberId })
            Assert.False((await PostAsync(app.Client, "/precontact", new { member_id = id })).GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task Cutover_replaying_a_corrected_older_v2_rejection_does_not_reopen_the_hold()
    {
        var source = new CutoverSource();
        await using var app = await pg.CreateAsync(operatorSource: source);
        await app.AuthorizeAsync();
        await SeedAsync(app, MergeTests.Original);
        var lookup = new { member_id = MergeTests.Original.MemberId };
        var bad = new { lookup.member_id, source_updated_at = "2026-01-11T10:00:00Z", status = "ACTIVE" };
        var v2 = new { version = "v2" };
        source.SetRows(bad);
        using var failure = await app.Client.PostAsJsonAsync("/ingest", v2);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failure.StatusCode);
        Assert.False((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
        source.SetRows(new { lookup.member_id, source_updated_at = "2026-01-12T10:00:00Z",
            status = "ACTIVE", consent = new { outreach = "GRANTED" } });
        await PostAsync(app.Client, "/ingest", v2);
        var verified = await BusinessDigestAsync(app);
        source.SetRows(bad);
        using var replay = await app.Client.PostAsJsonAsync("/ingest", v2);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.StatusCode);
        Assert.True((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
        Assert.Equal(verified, await BusinessDigestAsync(app));
    }

    [Fact]
    public async Task Cutover_missing_v1_dictionary_is_reported_without_stopping_independent_v2_or_claims()
    {
        var source = new CutoverSource { MissingDictionary = true };
        await using var app = await pg.CreateAsync(operatorSource: source);
        await app.AuthorizeAsync();
        using var response = await app.Client.PostAsJsonAsync("/ingest", new { version = "v2" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var report = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("partial", report.GetProperty("status").GetString());
        Assert.Equal(5, report.GetProperty("new_v2_facts").GetInt32());
        Assert.Equal(8, report.GetProperty("new_claim_facts").GetInt32());
        Assert.Equal(1, report.GetProperty("rejected").GetInt32());
        Assert.Equal([HighlandExport.Metadata, HighlandExport.MembersV2, HighlandExport.Claims], source.Reads);
        source.MissingDictionary = false;
        var replay = await PostAsync(app.Client, "/ingest", new { version = "v2" });
        Assert.Equal(0, replay.GetProperty("changed").GetInt32());
        Assert.Equal("[]", await app.Client.GetStringAsync("/admin/quarantine"));
    }

    [Fact]
    public async Task Cutover_padded_key_updates_one_record_and_quarantine_is_local_to_the_failed_version()
    {
        var source = new CutoverSource();
        await using var app = await pg.CreateAsync(operatorSource: source);
        await app.AuthorizeAsync();
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        var good = (await WorklistAsync(app.Client)).Where(m => m.GetProperty("phone_block").ValueKind == JsonValueKind.Null)
            .Take(3).ToArray();
        var target = new { member_id = Id(good[0]) };
        var badTime = new { member_id = Id(good[1]) };
        var other = new { member_id = Id(good[2]) };
        var updated = "2026-12-26T12:00:00Z";
        var padded = $"  {target.member_id.ToLowerInvariant()} ";
        source.SetRows(new { member_id = padded, source_updated_at = updated, status = "ACTIVE" },
            new { badTime.member_id, consent = new { outreach = "GRANTED" }, source_updated_at = "invalid", status = "ACTIVE" });
        using var invalid = await app.Client.PostAsJsonAsync("/ingest", new { version = "v2" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        var status = (await app.Client.GetFromJsonAsync<JsonElement>("/admin/status")).GetProperty("counts");
        Assert.Equal(112, status.GetProperty("golden").GetInt32());
        Assert.Equal(2, status.GetProperty("held").GetInt32());
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        Assert.False((await PostAsync(app.Client, "/precontact", target)).GetProperty("allowed").GetBoolean());
        Assert.False((await PostAsync(app.Client, "/precontact", badTime)).GetProperty("allowed").GetBoolean());
        Assert.True((await PostAsync(app.Client, "/precontact", other)).GetProperty("allowed").GetBoolean());

        var corrected = new
        {
            member_id = padded, source_updated_at = updated, status = "DISENROLLED",
            consent = new { outreach = "UNSPECIFIED" }, lang = "vi", last_contact = (object?)null
        };
        source.SetRows(corrected);
        var result = await PostAsync(app.Client, "/ingest", new { version = "v2" });
        Assert.Equal(1, result.GetProperty("changed").GetInt32());
        Assert.Equal(1, result.GetProperty("new_v2_facts").GetInt32());
        var member = await PostAsync(app.Client, "/members/lookup", target);
        Assert.Equal("disenrolled", member.GetProperty("enrollment_status").GetString());
        Assert.Equal("unknown", member.GetProperty("outreach_consent").GetString());
        Assert.Equal("vi", member.GetProperty("preferred_language").GetString());
        Assert.False(member.GetProperty("listed").GetBoolean());
        Assert.True(member.GetProperty("first_name").GetString() == good[0].GetProperty("first_name").GetString());
        Assert.True(member.GetProperty("last_contact_at").GetString() == good[0].GetProperty("last_contact_at").GetString());
        Assert.Equal("disenrolled", (await PostAsync(app.Client, "/precontact", target)).GetProperty("reason").GetString());
        var hits = await PostAsync(app.Client, "/members/search", new { term = padded });
        Assert.Equal(1, hits.GetProperty("items").GetArrayLength());
        source.SetRows(corrected with { member_id = target.member_id });
        var replay = await PostAsync(app.Client, "/ingest", new { version = "v2" });
        Assert.Equal(0, replay.GetProperty("changed").GetInt32());
        Assert.Equal(0, replay.GetProperty("new_v2_facts").GetInt32());
        status = (await app.Client.GetFromJsonAsync<JsonElement>("/admin/status")).GetProperty("counts");
        Assert.Equal(112, status.GetProperty("golden").GetInt32());
        Assert.Equal(115, status.GetProperty("source_ids").GetInt32());
    }
}
