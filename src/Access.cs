using System.Security.Cryptography;
using System.Text;
using Highland.Storage;
using Npgsql;

namespace Highland;

public sealed record Caller(string Tenant, string Actor);
public sealed record SessionGrant(string AccessToken, string TokenType, int ExpiresIn);

public sealed class Access(Database database, IConfiguration config)
{
    public const string Tenant = "highland-bluff";
    public const string SafetyLead = "safety_lead";
    public const string Demo = "demo";
    internal const int LifetimeSeconds = 900;
    public bool DemoEnabled { get; } = string.Equals(config["HIGHLAND_REVIEW_SANDBOX"], "true", StringComparison.OrdinalIgnoreCase);
    private readonly byte[]? key = KeyDigest(config["HIGHLAND_API_KEY"]);
    private readonly byte[]? safetyKey = KeyDigest(config["HIGHLAND_MATEO_KEY"]);
    private readonly bool safetyConfigured = !string.IsNullOrEmpty(config["HIGHLAND_MATEO_KEY"]);

    public bool Configured => key is not null && (!safetyConfigured
        || safetyKey is not null && !CryptographicOperations.FixedTimeEquals(key, safetyKey));

    private static byte[]? KeyDigest(string? secret) =>
        secret is { Length: >= 32 and <= 512 } && secret.All(c => c is >= '!' and <= '~')
            ? SHA256.HashData(Encoding.ASCII.GetBytes(secret)) : null;

    private static byte[]? BearerDigest(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? KeyDigest(header[7..]) : null;
    }

    public async Task<IResult> ExchangeAsync(HttpRequest request, CancellationToken ct)
    {
        if (!Configured || !database.Initialized)
            return Results.StatusCode(503);
        if (BearerDigest(request) is not { } candidate)
            return Results.Unauthorized();
        var practice = CryptographicOperations.FixedTimeEquals(candidate, key!);
        var lead = safetyKey is not null && CryptographicOperations.FixedTimeEquals(candidate, safetyKey);
        if (!practice && !lead)
            return Results.Unauthorized();

        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var cleanup = new NpgsqlCommand("DELETE FROM access_tokens WHERE expires_at <= now()", connection);
        await cleanup.ExecuteNonQueryAsync(ct);
        return await IssueAsync(connection, Tenant, lead ? SafetyLead : "practice", ct);
    }

    internal static async Task<IResult> IssueAsync(NpgsqlConnection connection, string tenant, string actor, CancellationToken ct)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO access_tokens (digest, tenant, actor, expires_at)
            VALUES (@digest, @tenant, @actor, now() + @lifetime)
            """, connection);
        cmd.Parameters.AddWithValue("digest", KeyDigest(token)!);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("actor", actor);
        cmd.Parameters.AddWithValue("lifetime", TimeSpan.FromSeconds(LifetimeSeconds));
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.Ok(new SessionGrant(token, "Bearer", LifetimeSeconds));
    }

    public async Task<TenantSession?> ValidateAsync(HttpRequest request, CancellationToken ct)
    {
        if (BearerDigest(request) is not { } digest)
            return null;
        var connection = await database.Source.OpenConnectionAsync(ct);
        TenantSession? session = null;
        try
        {
            var caller = await LookupAsync(connection, digest, ct);
            if (caller is not null)
                session = database.Bind(connection, caller);
            return session;
        }
        finally
        {
            if (session is null)
                await connection.DisposeAsync();
        }
    }

    private async Task<Caller?> LookupAsync(NpgsqlConnection connection, byte[] digest, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT t.tenant, t.actor, s.tenant IS NOT NULL AS sandbox, s.expires_at > now() AS active
            FROM access_tokens t LEFT JOIN review_sandboxes s ON s.tenant = t.tenant
            WHERE t.digest = @digest AND t.expires_at > now()
            """, connection);
        cmd.Parameters.AddWithValue("digest", digest);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        var actor = reader.GetString(1);
        if (reader.GetBoolean(2))
            return DemoEnabled && actor == Demo && reader.GetBoolean(3) ? new Caller(reader.GetString(0), Demo) : null;
        return actor == "practice" || actor == SafetyLead && safetyConfigured
            ? new Caller(reader.GetString(0), actor) : null;
    }
}
