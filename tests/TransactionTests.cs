using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Highland.Tests.MergeTests;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task Failed_projection_keeps_the_running_receipt_and_rolls_back_all_business_changes()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original);
        var before = await BusinessDigestAsync(app);
        await using var trigger = app.Source.CreateCommand("""
            CREATE FUNCTION reject_projection() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'fixture_failure_must_not_escape'; END $$;
            CREATE TRIGGER reject_projection BEFORE INSERT ON member_versions
                FOR EACH ROW EXECUTE FUNCTION reject_projection();
            """);
        await trigger.ExecuteNonQueryAsync();

        var database = app.Services.GetRequiredService<Database>();
        await using var blocker = await database.OpenAsync(new(Access.Tenant, "practice"), default);
        await using var transaction = await blocker.BeginAsync(default);
        await blocker.ExecuteAsync("LOCK TABLE member_versions IN SHARE MODE", default);
        var import = app.Client.PostAsJsonAsync("/ingest", new { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await blocker.ScalarAsync("""
            SELECT EXISTS (SELECT FROM ingest_runs WHERE tenant = @tenant AND status = 'running')
            """, timeout.Token) is not true)
            await Task.Delay(20, timeout.Token);
        var pending = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status", timeout.Token);
        Assert.Equal("running", pending.GetProperty("runs")[0].GetProperty("status").GetString());
        var lookup = new { member_id = Original.MemberId };
        Assert.Equal("feed_unverified", (await PostAsync(app.Client, "/precontact", lookup)).GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/metrics", timeout.Token)).StatusCode);
        await transaction.CommitAsync();

        using var failed = await import;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.DoesNotContain("fixture_failure_must_not_escape", await failed.Content.ReadAsStringAsync());
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
        Assert.Equal("failed", status.GetProperty("runs")[0].GetProperty("status").GetString());
        Assert.Equal("projection_failed", status.GetProperty("last_error").GetProperty("code").GetString());
        Assert.Equal(before, await BusinessDigestAsync(app));
        Assert.False((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
        trigger.CommandText = "DROP TRIGGER reject_projection ON member_versions";
        await trigger.ExecuteNonQueryAsync();
        await SeedAsync(app, Original);
        Assert.False((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
        Assert.Equal("completed", (await PostAsync(app.Client, "/ingest", new { })).GetProperty("status").GetString());
        Assert.True((await PostAsync(app.Client, "/precontact", lookup)).GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task Concurrent_split_does_not_mix_old_aliases_with_new_detached_outcomes()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original, Original with { MemberId = "TEST-B" });
        var database = app.Services.GetRequiredService<Database>();
        await using var writer = await database.OpenAsync(new(Access.Tenant, "practice"), default);
        await using var transaction = await writer.BeginAsync(default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        await writer.LockAsync(ct);
        await writer.ExecuteAsync("LOCK TABLE outcomes IN ACCESS EXCLUSIVE MODE", ct);
        var history = PostAsync(app.Client, "/outcomes/history", new { member_id = "TEST-A" });
        // Wait for the request's second SELECT, after it has resolved the original aliases.
        while (await writer.ScalarAsync("""
            SELECT EXISTS (SELECT FROM pg_locks WHERE relation = 'outcomes'::regclass
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                AND NOT granted AND pid <> pg_backend_pid())
            """, ct) is not true)
            await Task.Delay(20, ct);
        await writer.ExecuteAsync("""
            INSERT INTO identity_decisions (tenant, reference, left_id, right_id, linked, actor)
            VALUES (@tenant, gen_random_uuid(), 'TEST-A', 'TEST-B', false, @actor)
            """, ct);
        await app.Services.GetRequiredService<Projection>().RefreshAsync(writer, ct);
        await writer.ExecuteAsync("""
            INSERT INTO outcomes (tenant, entry_id, idempotency_key, fingerprint, source_id, disposition, occurred_at, actor)
            VALUES (@tenant, gen_random_uuid(), gen_random_uuid(), 'detached', 'TEST-B', 'Reached', now(), @actor)
            """, ct);
        await transaction.CommitAsync(ct);
        Assert.Equal(0, (await history).GetProperty("items").GetArrayLength());
        var detached = await PostAsync(app.Client, "/outcomes/history", new { member_id = "TEST-B" });
        Assert.Equal(1, detached.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task An_unbound_populated_database_cannot_be_silently_adopted_even_in_the_same_year()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original);
        await using var unbind = app.Source.CreateCommand("DELETE FROM projection_policy");
        await unbind.ExecuteNonQueryAsync();
        await app.RestartAsync(Rules.Year);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Client.GetAsync("/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Client.GetAsync("/admin/status")).StatusCode);
    }
}
