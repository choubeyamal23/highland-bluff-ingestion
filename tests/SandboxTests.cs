using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    private static async Task<HttpClient> DemoAsync(TestService app)
    {
        var client = new HttpClient { BaseAddress = app.Client.BaseAddress };
        using var response = await client.PostAsync("/demo/session", null);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var token = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(900, token.GetProperty("expires_in").GetInt32());
        client.DefaultRequestHeaders.Authorization = new("Bearer", token.GetProperty("access_token").GetString());
        return client;
    }

    [Fact]
    public async Task Demo_is_opt_in_and_switching_it_off_refuses_existing_sandbox_tokens()
    {
        await using var app = await pg.CreateAsync();
        using var disabled = await app.Client.PostAsync("/demo/session", null);
        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        Assert.False((await app.Client.GetFromJsonAsync<JsonElement>("/")).GetProperty("sandbox_enabled").GetBoolean());
        app.DemoEnabled = true;
        await app.RestartAsync();
        using var form = new FormUrlEncodedContent([]);
        using var powershell = await app.Client.PostAsync("/demo/session", form);
        Assert.Equal(HttpStatusCode.OK, powershell.StatusCode);
        using var demo = await DemoAsync(app);
        app.DemoEnabled = false;
        await app.RestartAsync();
        app.Client.DefaultRequestHeaders.Authorization = demo.DefaultRequestHeaders.Authorization;
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.GetAsync("/session")).StatusCode);
        await app.AuthorizeAsync();
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/session")).StatusCode);
    }

    [Fact]
    public async Task Two_sandboxes_and_the_seed_have_independent_replay_outcomes_metrics_and_lifetimes()
    {
        await using var app = await pg.CreateAsync(demo: true);
        var root = await app.Client.GetFromJsonAsync<JsonElement>("/");
        Assert.True(root.GetProperty("sandbox_enabled").GetBoolean());
        using var spoof = await app.Client.PostAsJsonAsync("/demo/session", new { tenant = Access.Tenant });
        Assert.Equal(HttpStatusCode.BadRequest, spoof.StatusCode);
        await app.AuthorizeAsync();
        using var inherited = await app.Client.PostAsync("/demo/session", null);
        Assert.Equal(HttpStatusCode.BadRequest, inherited.StatusCode);
        using var a = await DemoAsync(app);
        using var b = await DemoAsync(app);
        var actorA = await a.GetFromJsonAsync<JsonElement>("/session");
        var actorB = await b.GetFromJsonAsync<JsonElement>("/session");
        var tenantA = actorA.GetProperty("tenant").GetString()!;
        Assert.Equal(Access.Demo, actorA.GetProperty("actor").GetString());
        Assert.NotEqual(Access.Tenant, tenantA);
        Assert.NotEqual(tenantA, actorB.GetProperty("tenant").GetString());
        using var forbidden = await a.PostAsJsonAsync("/admin/confirm-safety", new { });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var rejected = await app.Services.GetRequiredService<Ingestion>().ImportAsync(
            new(tenantA, Access.Demo), SnapshotOf(MergeTests.Original), null, default);
        Assert.Equal("demo_fixtures_unavailable", rejected.Error);
        var seed = await PostAsync(app.Client, "/ingest", new { });
        Assert.Equal(113, seed.GetProperty("changed").GetInt32());
        foreach (var demo in new[] { a, b })
        {
            var status = await demo.GetFromJsonAsync<JsonElement>("/admin/status");
            Assert.Equal(0, status.GetProperty("run_count").GetInt32());
            var initial = await PostAsync(demo, "/ingest", new { });
            Assert.Equal(113, initial.GetProperty("changed").GetInt32());
        }
        Assert.Equal(128, (await PostAsync(a, "/ingest", new { })).GetProperty("duplicates").GetInt32());
        var first = (await PostAsync(a, "/worklist", new { limit = 1 })).GetProperty("items")[0];
        var request = new
        {
            member_id = Id(first), idempotency_key = Guid.NewGuid(), outcome = "no_answer",
            occurred_at = DateTimeOffset.UtcNow, version_id = first.GetProperty("version_id")
        };
        await PostAsync(a, "/outcomes", request);
        using var crossVersion = await b.PostAsJsonAsync("/outcomes", request);
        Assert.Equal(HttpStatusCode.NotFound, crossVersion.StatusCode);
        foreach (var isolated in new[] { b, app.Client })
        {
            var history = await PostAsync(isolated, "/outcomes/history", new { request.member_id });
            Assert.Equal(0, history.GetProperty("items").GetArrayLength());
            Assert.Contains("highland_outcomes 0", await isolated.GetStringAsync("/metrics"));
        }

        await using var expire = app.Source.CreateCommand("""
            INSERT INTO tenants VALUES ('demo-00000000000000000000000000000000');
            UPDATE review_sandboxes SET created_at = now() - interval '20 minutes',
                expires_at = now() - interval '5 minutes' WHERE tenant = @expired
            """);
        expire.Parameters.AddWithValue("expired", tenantA);
        await expire.ExecuteNonQueryAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await a.GetAsync("/admin/status")).StatusCode);
        var cleaner = app.Services.GetRequiredService<ReviewSandboxes>();
        await cleaner.CleanupAsync(default);
        await cleaner.CleanupAsync(default);
        await using var verify = app.Source.CreateCommand("""
            SELECT NOT EXISTS (SELECT FROM tenants WHERE tenant = @expired)
                AND EXISTS (SELECT FROM tenants WHERE tenant = 'demo-00000000000000000000000000000000')
                AND NOT EXISTS (SELECT FROM outcomes WHERE tenant = @expired)
                AND NOT EXISTS (SELECT FROM member_versions WHERE tenant = @expired)
                AND NOT EXISTS (SELECT FROM evidence WHERE tenant = @expired)
            """);
        verify.Parameters.AddWithValue("expired", tenantA);
        Assert.True(await verify.ExecuteScalarAsync() is true);
        Assert.Equal(94, (await WorklistAsync(b)).Count);
        Assert.Equal(94, (await WorklistAsync(app.Client)).Count);
    }

    [Fact]
    public async Task Demo_start_rate_and_capacity_are_shared_and_bounded_even_after_restart()
    {
        await using var app = await pg.CreateAsync(demo: true);
        var starts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var response = await app.Client.PostAsync("/demo/session", null);
            return response.StatusCode;
        }));
        Assert.Equal(6, starts.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(2, starts.Count(s => s == HttpStatusCode.TooManyRequests));
        await app.RestartAsync();
        using var retry = await app.Client.PostAsync("/demo/session", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, retry.StatusCode);
        Assert.NotNull(retry.Headers.RetryAfter);
        await using var fill = app.Source.CreateCommand("""
            UPDATE review_sandboxes SET created_at = now() - interval '2 minutes', expires_at = now() + interval '10 minutes';
            WITH ids AS (SELECT gen_random_uuid() AS id FROM generate_series(1,14)),
            tenants_created AS (
                INSERT INTO tenants SELECT 'demo-' || replace(id::text, '-', '') FROM ids RETURNING tenant
            )
            INSERT INTO review_sandboxes (sandbox_id, tenant, created_at, expires_at)
            SELECT substring(tenant FROM 6)::uuid, tenant, now() - interval '2 minutes', now() + interval '10 minutes'
            FROM tenants_created
            """);
        await fill.ExecuteNonQueryAsync();
        using var full = await app.Client.PostAsync("/demo/session", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, full.StatusCode);
        await app.AuthorizeAsync();
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/admin/status")).StatusCode);
    }
}
