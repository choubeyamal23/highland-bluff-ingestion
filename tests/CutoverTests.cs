using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;
using Microsoft.Extensions.DependencyInjection;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    private static async Task CheckOverlapAsync(HttpClient client)
    {
        var status = await client.GetFromJsonAsync<JsonElement>("/admin/status");
        var counts = status.GetProperty("counts");
        Assert.Equal(113, counts.GetProperty("golden").GetInt32());
        Assert.Equal(116, counts.GetProperty("source_ids").GetInt32());
        Assert.Equal(115, counts.GetProperty("v1_member_facts").GetInt32());
        Assert.Equal(5, counts.GetProperty("v2_member_facts").GetInt32());
        Assert.Equal(8, counts.GetProperty("claim_facts").GetInt32());
        Assert.Equal(16, counts.GetProperty("revoked").GetInt32());
        Assert.Equal(1, counts.GetProperty("deceased").GetInt32());
        Assert.Equal(0, status.GetProperty("quarantine").GetArrayLength());
        var metrics = await client.GetStringAsync("/metrics");
        Assert.Contains("highland_member_facts_by_version{version=\"v1\"} 115", metrics);
        Assert.Contains("highland_member_facts_by_version{version=\"v2\"} 5", metrics);

        var list = await WorklistAsync(client, limit: 7);
        var listed = list.Select(Id).ToHashSet();
        Assert.Equal(94, list.Count);
        Assert.Equal(94, list.Select(Id).Distinct().Count());
        Assert.Equal(41, list.Count(m => m.GetProperty("score").GetInt32() == 2));
        Assert.Equal(53, list.Count(m => m.GetProperty("score").GetInt32() == 1));
        Assert.Equal(135, list.Sum(m => m.GetProperty("open_gaps").GetArrayLength()));
        Assert.Equal(61, list.Count(m => m.GetProperty("phone_block").ValueKind == JsonValueKind.Null));
        Assert.True(list.All(m => m.GetProperty("outreach_consent").GetString() != "revoked"
            && m.GetProperty("enrollment_status").GetString() is not ("deceased" or "disenrolled")));
        Assert.True(list.Select(Id).SequenceEqual(list.OrderByDescending(m => m.GetProperty("score").GetInt32())
            .ThenBy(Id, StringComparer.Ordinal).Select(Id)));

        var original = await SourceRowsAsync();
        var overlaps = 0;
        foreach (var row in await CorvanaTests.RowsAsync())
        {
            var id = row.GetProperty("member_id").GetString()!;
            var lookup = new { member_id = $"  {id.ToLowerInvariant()} " };
            var member = await PostAsync(client, "/members/lookup", lookup);
            Assert.True(Id(member) == id);
            Assert.Equal(1, member.GetProperty("aliases").GetArrayLength());
            var permission = await PostAsync(client, "/precontact", lookup);
            Assert.False(permission.GetProperty("allowed").GetBoolean());
            Assert.Equal(JsonValueKind.Null, permission.GetProperty("phone").ValueKind);
            if (!original.TryGetValue(id, out var old))
            {
                var present = listed.Contains(id);
                Assert.True(present, "New v2 person missing from the list");
                Assert.Equal("unusable_phone", permission.GetProperty("reason").GetString());
                Assert.Equal(JsonValueKind.Null, member.GetProperty("last_contact_at").ValueKind);
                continue;
            }
            overlaps++;
            var latestV2 = row.GetProperty("source_updated_at").GetDateTimeOffset() > new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
            var name = latestV2 ? row.GetProperty("name").GetProperty("given") : old.GetProperty("first_name");
            Assert.True(member.GetProperty("first_name").GetString() == name.GetString());
            var language = latestV2 ? row.GetProperty("lang") : old.GetProperty("preferred_language");
            Assert.True(member.GetProperty("preferred_language").GetString() == language.GetString());
            var contact = row.GetProperty("last_contact").GetProperty("ts").GetDateTimeOffset();
            var previous = old.GetProperty("last_contact_at");
            if (previous.ValueKind != JsonValueKind.Null && previous.GetDateTimeOffset() > contact)
                contact = previous.GetDateTimeOffset();
            Assert.True(member.GetProperty("last_contact_at").GetDateTimeOffset() == contact);
            var denied = old.GetProperty("outreach_consent").GetString() == "revoked"
                || row.GetProperty("consent").GetProperty("outreach").GetString() == "DENIED";
            var deceased = row.GetProperty("status").GetString() == "DECEASED";
            Assert.Equal(denied, member.GetProperty("outreach_consent").GetString() == "revoked");
            Assert.Equal(deceased, member.GetProperty("enrollment_status").GetString() == "deceased");
            Assert.Equal(!denied && !deceased, listed.Contains(id));
            if (old.GetProperty("outreach_consent").GetString() == "revoked")
            {
                Assert.Equal(0, member.GetProperty("score").GetInt32());
                Assert.Contains("GSD", member.GetProperty("closed_gaps").EnumerateArray().Select(v => v.GetString()));
            }
        }
        Assert.Equal(4, overlaps);
    }

    [Fact]
    public async Task Cutover_preserves_history_and_read_availability_then_retires_only_v1_members()
    {
        await using var app = await pg.CreateAsync(demo: true);
        await app.AuthorizeAsync();
        var first = await PostAsync(app.Client, "/ingest", new { version = "v1" });
        Assert.Equal(112, first.GetProperty("changed").GetInt32());
        var before = await WorklistAsync(app.Client);
        var affected = (await CorvanaTests.RowsAsync()).Select(r => r.GetProperty("member_id").GetString()).ToHashSet();
        var kept = before.First(m => affected.Contains(Id(m)) && m.GetProperty("phone_block").ValueKind == JsonValueKind.Null);
        await PostAsync(app.Client, "/admin/coverage", new
        {
            member_id = Id(kept), care_manager = "temporary-cover",
            starts_at = DateTimeOffset.UtcNow.AddHours(-1), ends_at = DateTimeOffset.UtcNow.AddHours(1)
        });
        var request = new { member_id = Id(kept), idempotency_key = Guid.NewGuid(),
            outcome = "no_answer", occurred_at = "2026-01-01T00:00:00Z" };
        var saved = await PostAsync(app.Client, "/outcomes", request);
        var db = app.Services.GetRequiredService<Database>();
        await using (var blocker = await db.OpenAsync(new(Access.Tenant, "practice"), default))
        await using (var tx = await blocker.BeginAsync(default))
        {
            await blocker.ExecuteAsync("LOCK TABLE member_versions IN SHARE MODE", default);
            var upgrade = PostAsync(app.Client, "/ingest", new { });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await blocker.ScalarAsync("""
                SELECT EXISTS (SELECT FROM pg_locks WHERE relation = 'member_versions'::regclass
                    AND database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND NOT granted)
                """, timeout.Token) is not true)
                await Task.Delay(20, timeout.Token);
            Assert.True(before.Select(Id).SequenceEqual((await WorklistAsync(app.Client)).Select(Id)));
            var lookup = await PostAsync(app.Client, "/members/lookup", new { request.member_id });
            Assert.True(Id(lookup) == request.member_id);
            await tx.CommitAsync();
            var result = await upgrade;
            Assert.Equal(5, result.GetProperty("changed").GetInt32());
            Assert.Equal(5, result.GetProperty("new_v2_facts").GetInt32());
            Assert.Equal(0, result.GetProperty("new_v1_facts").GetInt32());
            Assert.Equal(123, result.GetProperty("duplicates").GetInt32());
        }
        await CheckOverlapAsync(app.Client);
        var baseline = await BusinessDigestAsync(app);
        foreach (var version in new[] { "v1", "v2", "both" })
        {
            var again = await PostAsync(app.Client, "/ingest", new { version });
            Assert.Equal(0, again.GetProperty("changed").GetInt32());
            Assert.Equal(baseline, await BusinessDigestAsync(app));
        }
        app.V1Enabled = false;
        await app.RestartAsync();
        await app.AuthorizeAsync();
        var rerun = await PostAsync(app.Client, "/ingest", new { });
        Assert.Equal(0, rerun.GetProperty("v1_rows").GetInt32());
        Assert.Equal(5, rerun.GetProperty("v2_rows").GetInt32());
        Assert.Equal(8, rerun.GetProperty("claim_rows").GetInt32());
        Assert.Equal(13, rerun.GetProperty("duplicates").GetInt32());
        foreach (var body in new object[] { new { version = "v1" }, new { version = "both" }, new { page = 1 } })
        {
            using var disabled = await app.Client.PostAsJsonAsync("/ingest", body);
            Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
        }
        Assert.Equal(baseline, await BusinessDigestAsync(app));
        app.IngestPaused = true;
        await app.RestartAsync();
        await app.AuthorizeAsync();
        using var paused = await app.Client.PostAsJsonAsync("/ingest", new { version = "v2" });
        Assert.Equal(HttpStatusCode.Conflict, paused.StatusCode);
        Assert.Equal("ingest_paused", (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        await CheckOverlapAsync(app.Client);
        Assert.Equal("replayed", (await PostAsync(app.Client, "/outcomes", request)).GetProperty("status").GetString());
        app.IngestPaused = false;
        app.V1Enabled = true;
        await app.RestartAsync();
        await app.AuthorizeAsync();
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        Assert.Equal(baseline, await BusinessDigestAsync(app));
        var team = await WorklistAsync(app.Client, "temporary-cover");
        Assert.True(Assert.Single(team.Select(m => Id(m) == request.member_id)));
        Assert.Equal(saved.GetProperty("entry_id").GetGuid(), (await PostAsync(app.Client, "/outcomes", request)).GetProperty("entry_id").GetGuid());
        await CheckOverlapAsync(app.Client);
    }

    [Fact]
    public async Task Cutover_hard_stops_deny_stale_checks_and_even_the_lead_cannot_reinstate()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync(lead: true);
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        var oldList = await WorklistAsync(app.Client);
        var original = await SourceRowsAsync();
        await PostAsync(app.Client, "/ingest", new { version = "v2" });
        var stops = 0;
        foreach (var row in await CorvanaTests.RowsAsync())
        {
            var id = row.GetProperty("member_id").GetString()!;
            var dead = row.GetProperty("status").GetString() == "DECEASED";
            if (!dead && row.GetProperty("consent").GetProperty("outreach").GetString() != "DENIED"
                && (!original.TryGetValue(id, out var prior) || prior.GetProperty("outreach_consent").GetString() != "revoked"))
                continue;
            stops++;
            var member = await PostAsync(app.Client, "/members/lookup", new { member_id = id });
            var previous = oldList.FirstOrDefault(m => Id(m) == id);
            var check = new { member_id = id, version_id = (previous.ValueKind == JsonValueKind.Undefined
                ? member : previous).GetProperty("version_id") };
            using var attempt = await app.Client.PostAsJsonAsync("/admin/confirm-safety",
                new { check.member_id, version_id = member.GetProperty("version_id"), reason = "safety_confirmation" });
            Assert.Equal(HttpStatusCode.Conflict, attempt.StatusCode);
            var blocked = await PostAsync(app.Client, "/precontact", check);
            Assert.Equal(dead ? "deceased" : "revoked", blocked.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, blocked.GetProperty("phone").ValueKind);
        }
        Assert.Equal(3, stops);
    }

    [Fact]
    public async Task Cutover_demo_remains_complete_when_operator_v1_is_off_and_reverse_order_converges()
    {
        await using var app = await pg.CreateAsync(demo: true);
        app.V1Enabled = false;
        await app.RestartAsync();
        using var forward = await DemoAsync(app);
        using var reverse = await DemoAsync(app);
        var first = await PostAsync(forward, "/ingest", new { });
        Assert.Equal(115, first.GetProperty("v1_rows").GetInt32());
        Assert.Equal(5, first.GetProperty("v2_rows").GetInt32());
        Assert.Equal(113, first.GetProperty("changed").GetInt32());
        var replay = await PostAsync(forward, "/ingest", new { });
        Assert.Equal(128, replay.GetProperty("duplicates").GetInt32());
        Assert.Equal(0, replay.GetProperty("changed").GetInt32());
        var partial = await PostAsync(reverse, "/ingest", new { version = "v2" });
        Assert.Equal(5, partial.GetProperty("changed").GetInt32());
        await PostAsync(reverse, "/ingest", new { version = "v1" });
        await CheckOverlapAsync(forward);
        await CheckOverlapAsync(reverse);
        await using var compare = app.Source.CreateCommand("""
            SELECT count(*) FROM (
                SELECT member_id FROM members GROUP BY member_id HAVING count(*) = 2 AND count(DISTINCT fingerprint) = 1
            ) identical
            """);
        Assert.Equal(113L, await compare.ExecuteScalarAsync());
    }
}
