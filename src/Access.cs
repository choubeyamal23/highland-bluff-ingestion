using System.Security.Cryptography;
using System.Text;

namespace Highland;

public sealed record Caller(string Tenant, string Actor);

public sealed class Access(Database database, IConfiguration config)
{
    public const string Tenant = "highland-bluff";
    public const string SafetyLead = "safety_lead";
    private const int LifetimeSeconds = 900;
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

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var cmd = database.Source.CreateCommand("""
            DELETE FROM access_tokens WHERE expires_at <= now();
            INSERT INTO access_tokens (digest, tenant, actor, expires_at)
            VALUES (@digest, @tenant, @actor, now() + @lifetime);
            """);
        cmd.Parameters.AddWithValue("digest", KeyDigest(token)!);
        cmd.Parameters.AddWithValue("tenant", Tenant);
        cmd.Parameters.AddWithValue("actor", lead ? SafetyLead : "practice");
        cmd.Parameters.AddWithValue("lifetime", TimeSpan.FromSeconds(LifetimeSeconds));
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.Ok(new { access_token = token, token_type = "Bearer", expires_in = LifetimeSeconds });
    }

    public async Task<Caller?> ValidateAsync(HttpRequest request, CancellationToken ct)
    {
        if (BearerDigest(request) is not { } digest)
            return null;
        await using var cmd = database.Source.CreateCommand("""
            SELECT tenant, actor FROM access_tokens WHERE digest = @digest AND expires_at > now()
            """);
        cmd.Parameters.AddWithValue("digest", digest);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        var actor = reader.GetString(1);
        return actor == "practice" || actor == SafetyLead && safetyConfigured
            ? new Caller(reader.GetString(0), actor) : null;
    }
}
