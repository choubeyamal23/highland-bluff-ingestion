using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;
using Microsoft.Extensions.DependencyInjection;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task Operational_surfaces_and_logs_are_scoped_and_do_not_emit_identifiers_or_tokens()
    {
        await using var app = await pg.CreateAsync();
        using var anonymous = await app.Client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await app.AuthorizeAsync();
        var marker = $"PRIVATE-{Guid.NewGuid():N}".ToUpperInvariant();
        var fact = MergeTests.Original with { MemberId = marker, FirstName = marker, CareManager = marker };
        await SeedAsync(app, fact);
        var batch = SnapshotOf();
        batch.Rejections.Add(new(HighlandExport.Members, 1, 1, marker, "invalid_consent",
            JsonSerializer.SerializeToUtf8Bytes(fact)));
        await app.Services.GetRequiredService<Ingestion>().ImportAsync(new(Access.Tenant, "practice"), batch, null, default);
        var prior = Console.Error;
        using var capture = new StringWriter();
        try
        {
            Console.SetError(capture);
            using var bad = await app.Client.PostAsJsonAsync("/members/lookup", new { member_id = marker, unknown = marker });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            var echoed = (await bad.Content.ReadAsStringAsync()).Contains(marker);
            Assert.False(echoed, "Validation error echoed input");
            using var good = await app.Client.PostAsJsonAsync("/members/lookup", new { member_id = marker });
            Assert.True(good.IsSuccessStatusCode);
            Assert.True(good.Headers.CacheControl?.NoStore);
            Assert.Equal("/members/lookup", good.RequestMessage?.RequestUri?.PathAndQuery);
        }
        finally
        {
            Console.SetError(prior);
        }
        var surfaces = new List<string> { capture.ToString() };
        foreach (var route in new[] { "/admin/audit", "/admin/status", "/admin/quarantine", "/metrics" })
            surfaces.Add(await app.Client.GetStringAsync(route));
        foreach (var text in surfaces)
        {
            var leaked = text.Contains(marker, StringComparison.OrdinalIgnoreCase) || text.Contains(fact.Phone!)
                || text.Contains(app.Client.DefaultRequestHeaders.Authorization!.Parameter!);
            Assert.False(leaked, "Sensitive test input reached an operational surface");
        }
        Assert.Contains("highland_held 1", surfaces[^1]);
        Assert.Contains("highland_active_dead_letters 1", surfaces[^1]);
        Assert.Contains("highland_request_duration_seconds_count{operation=\"lookup\"} 1", surfaces[^1]);
        Assert.Contains("highland_request_failures_total{operation=\"lookup\"} 1", surfaces[^1]);
        using var other = await app.SecondTenantAsync();
        var independent = await other.GetStringAsync("/metrics");
        Assert.Contains("highland_golden 0", independent);
        Assert.DoesNotContain("operation=\"lookup\"", independent);
        Assert.Equal("[]", await other.GetStringAsync("/admin/audit"));
    }

    [Fact]
    public async Task Version_and_outcome_references_join_the_protected_trace_to_the_audit()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, MergeTests.Original, MergeTests.Original with { MemberId = "TEST-B" });
        var receipt = await PostAsync(app.Client, "/outcomes", new
        {
            member_id = "TEST-A", idempotency_key = Guid.NewGuid(), outcome = "reached", occurred_at = DateTimeOffset.UtcNow
        });
        var trace = await PostAsync(app.Client, "/admin/provenance", new { member_id = "TEST-B" });
        Assert.Equal(2, trace.GetProperty("sources").GetArrayLength());
        Assert.Equal(trace.GetProperty("field_sources").GetProperty("last_contact").GetString(),
            trace.GetProperty("outcomes")[0].GetProperty("hash").GetString());
        var audit = await app.Client.GetFromJsonAsync<JsonElement>("/admin/audit");
        Assert.Contains(audit.EnumerateArray(), e => e.GetProperty("action").GetString() == "outcome"
            && e.GetProperty("reference").GetGuid() == receipt.GetProperty("entry_id").GetGuid());
        Assert.Contains(audit.EnumerateArray(), e => e.GetProperty("result").GetString() == "linked"
            && e.GetProperty("reference").GetGuid() == trace.GetProperty("version_id").GetGuid());
    }
}
