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
        public bool MissingDictionary { get; set; }

        public Task<byte[]> ReadAsync(string feed, int page, CancellationToken ct)
        {
            Reads.Add(feed);
            if (feed == HighlandExport.Metadata && MissingDictionary)
                throw new FileNotFoundException();
            return feed == HighlandExport.MembersV2 && V2 is not null
                ? Task.FromResult(V2) : bundled.ReadAsync(feed, page, ct);
        }

        public void SetRows(params object[] rows) => V2 = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version = 2, page = 1, total_pages = 1, data = rows
        });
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
        source.V2 = null;
        var report = await PostAsync(app.Client, "/ingest", new { });
        Assert.Equal(0, report.GetProperty("changed").GetInt32());
        Assert.DoesNotContain(HighlandExport.Members, source.Reads);
        Assert.Contains(HighlandExport.Metadata, source.Reads);
        Assert.Contains(HighlandExport.Claims, source.Reads);
        Assert.True((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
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
