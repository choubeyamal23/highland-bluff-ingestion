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
        partial.Rejections.Add(new(HighlandExport.Members, 1, 1, a.MemberId, "invalid_consent", [1, 2]));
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
