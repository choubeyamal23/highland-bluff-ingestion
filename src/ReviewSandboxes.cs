using System.Text.Json;
using Highland.Api;
using Highland.Feeds;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;

namespace Highland;

public sealed class ReviewSandboxes(Database database, Access access, FixtureFeed feed, ServiceMetrics metrics)
    : BackgroundService
{
    private const int ActiveLimit = 20;
    private const int StartsPerMinute = 6;

    public async Task<IResult> CreateAsync(HttpContext context, CancellationToken ct)
    {
        if (!access.DemoEnabled)
            return Results.NotFound();
        if (context.Request.Headers.ContainsKey("Authorization"))
            return Results.BadRequest(new { error = "start_without_credentials" });
        // PowerShell sends a form content type even on a bodyless POST. Never bind tenant input.
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            if (!context.Request.HasJsonContentType())
                return Results.BadRequest(new { error = "empty_request_required" });
            try
            {
                var body = await context.Request.ReadFromJsonAsync<JsonElement>(ct);
                if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any())
                    return Results.BadRequest(new { error = "empty_request_required" });
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "invalid_request" });
            }
        }
        if (!access.Configured || !database.Initialized)
            return Results.StatusCode(503);

        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(81127402)", connection, transaction);
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.CommandText = """
            SELECT count(*) < @capacity AND count(*) FILTER (WHERE created_at > now() - interval '1 minute') < @rate
            FROM review_sandboxes
            """;
        cmd.Parameters.AddWithValue("capacity", ActiveLimit);
        cmd.Parameters.AddWithValue("rate", StartsPerMinute);
        if (await cmd.ExecuteScalarAsync(ct) is not true)
        {
            context.Response.Headers.RetryAfter = "60";
            return Results.Json(new { error = "demo_capacity" }, statusCode: 429);
        }
        if (!(await feed.ReadAsync(ct, ExportMode.Both)).PublicFixture)
            return Results.StatusCode(503);

        var id = Guid.NewGuid();
        var tenant = $"demo-{id:N}";
        cmd.CommandText = """
            INSERT INTO tenants (tenant) VALUES (@tenant);
            INSERT INTO review_sandboxes (sandbox_id, tenant, expires_at)
            VALUES (@id, @tenant, now() + @lifetime);
            """;
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("lifetime", TimeSpan.FromSeconds(Access.LifetimeSeconds));
        await cmd.ExecuteNonQueryAsync(ct);
        var token = await Access.IssueAsync(connection, tenant, Access.Demo, ct);
        await transaction.CommitAsync(ct);
        return token;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Expire existing sandboxes even after the public entry point has been switched off.
        while (!database.Initialized)
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await CleanupAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                Console.Error.WriteLine("sandbox_cleanup_failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task CleanupAsync(CancellationToken ct)
    {
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // The marker is mandatory. A tenant name prefix alone must never authorize data removal.
        await using var cmd = new NpgsqlCommand("""
            WITH expired AS MATERIALIZED (
                SELECT tenant FROM review_sandboxes
                WHERE expires_at <= now() AND tenant = 'demo-' || replace(sandbox_id::text, '-', '')
                FOR UPDATE SKIP LOCKED
            )
            SELECT tenant FROM expired WHERE pg_try_advisory_xact_lock(hashtextextended(tenant, 0))
            """, connection, transaction);
        var expired = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                expired.Add(reader.GetString(0));
        if (expired.Count > 0)
        {
            cmd.CommandText = """
                DELETE FROM access_tokens WHERE tenant = ANY(@expired);
                DELETE FROM review_acknowledgments WHERE tenant = ANY(@expired);
                DELETE FROM members WHERE tenant = ANY(@expired);
                DELETE FROM member_versions WHERE tenant = ANY(@expired);
                DELETE FROM coverage WHERE tenant = ANY(@expired);
                DELETE FROM outcomes WHERE tenant = ANY(@expired);
                DELETE FROM identity_decisions WHERE tenant = ANY(@expired);
                DELETE FROM separations WHERE tenant = ANY(@expired);
                DELETE FROM safety_confirmations WHERE tenant = ANY(@expired);
                DELETE FROM evidence WHERE tenant = ANY(@expired);
                DELETE FROM quarantine WHERE tenant = ANY(@expired);
                DELETE FROM ingest_runs WHERE tenant = ANY(@expired);
                DELETE FROM audit WHERE tenant = ANY(@expired);
                DELETE FROM review_sandboxes WHERE tenant = ANY(@expired);
                DELETE FROM tenants WHERE tenant = ANY(@expired);
                """;
            cmd.Parameters.AddWithValue("expired", expired.ToArray());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        metrics.Forget(expired);
    }
}
