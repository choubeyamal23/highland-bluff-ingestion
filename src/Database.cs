using Highland.Domain;
using Highland.Storage;
using Npgsql;

namespace Highland;

public sealed class Database(IConfiguration configuration, Policy policy, Projection projection) : BackgroundService
{
    private readonly NpgsqlDataSource? source = Configure(configuration);
    private volatile bool migrated;
    private volatile bool policyMismatch;

    public NpgsqlDataSource Source => source ?? throw new InvalidOperationException("database_unconfigured");
    public bool Initialized => migrated;
    public bool PolicyMismatch => policyMismatch;
    public async Task<TenantSession> OpenAsync(Caller caller, CancellationToken ct) =>
        Bind(await Source.OpenConnectionAsync(ct), caller);
    public TenantSession Bind(NpgsqlConnection connection, Caller caller) => new(connection, caller, policy.Year);

    private static NpgsqlDataSource? Configure(IConfiguration config)
    {
        if (new[] { "PGHOST", "PGDATABASE", "PGUSER", "PGPASSWORD" }.Any(k => string.IsNullOrWhiteSpace(config[k]))
            || !int.TryParse(config["PGPORT"], out var port) || port is < 1 or > 65535)
            return null;

        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = config["PGHOST"],
            Port = port,
            Database = config["PGDATABASE"],
            Username = config["PGUSER"],
            Password = config["PGPASSWORD"],
            MaxPoolSize = 16,
            MaxAutoPrepare = 32,
            AutoPrepareMinUsages = 3,
            Timeout = 4,
            CommandTimeout = 30,
            IncludeErrorDetail = false
        };
        return NpgsqlDataSource.Create(settings.ConnectionString);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (source is null)
        {
            Console.Error.WriteLine("database_unconfigured");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await MigrateAsync(stoppingToken))
                {
                    policyMismatch = true;
                    Console.Error.WriteLine("projection_policy_mismatch");
                    return;
                }
                migrated = true;
                return;
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            {
                Console.Error.WriteLine("database_initialization_failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task<bool> MigrateAsync(CancellationToken ct)
    {
        await using var connection = await Source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(81127401);
            CREATE TABLE IF NOT EXISTS schema_migrations (
                name text PRIMARY KEY,
                applied_at timestamptz NOT NULL DEFAULT now()
            );
            """, connection, transaction);
        await cmd.ExecuteNonQueryAsync(ct);
        var assembly = typeof(Database).Assembly;
        foreach (var name in assembly.GetManifestResourceNames()
            .Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            cmd.CommandText = "INSERT INTO schema_migrations(name) VALUES (@name) ON CONFLICT DO NOTHING";
            cmd.Parameters.AddWithValue("name", name);
            var apply = await cmd.ExecuteNonQueryAsync(ct) == 1;
            cmd.Parameters.Clear();
            if (!apply)
                continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            cmd.CommandText = await reader.ReadToEndAsync(ct);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        // One active generation: a process must not serve an old projection after tenant-wide safety writes.
        cmd.CommandText = """
            INSERT INTO projection_policy (measure_year, fingerprint)
            SELECT @year, @key WHERE NOT EXISTS (SELECT FROM member_versions)
                AND NOT EXISTS (SELECT FROM evidence) AND NOT EXISTS (SELECT FROM outcomes)
            ON CONFLICT DO NOTHING;
            SELECT EXISTS (SELECT FROM projection_policy WHERE measure_year = @year AND fingerprint = @key)
            """;
        cmd.Parameters.AddWithValue("year", policy.Year);
        cmd.Parameters.AddWithValue("key", policy.ProjectionKey);
        if (await cmd.ExecuteScalarAsync(ct) is not true)
            return false;
        // Stage 2 could release a historical opt-out or death after manual confirmation.
        // Re-evaluate only stores with approvals, atomically before this process can serve requests.
        cmd.CommandText = """
            INSERT INTO schema_migrations (name) VALUES ('012_absolute_stops') ON CONFLICT DO NOTHING
            """;
        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
        {
            cmd.CommandText = "SELECT DISTINCT tenant FROM safety_confirmations ORDER BY tenant";
            var tenants = new List<string>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    tenants.Add(reader.GetString(0));
            foreach (var tenant in tenants)
            {
                var session = Bind(connection, new Caller(tenant, "policy_upgrade"));
                await session.LockAsync(ct);
                await projection.RefreshAsync(session, ct);
            }
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> ReadyAsync(CancellationToken ct)
    {
        if (!migrated)
            return false;
        await using var cmd = Source.CreateCommand("""
            SELECT EXISTS (SELECT FROM tenants WHERE tenant = @tenant)
                AND to_regclass('access_tokens') IS NOT NULL
                AND to_regclass('routed_members') IS NOT NULL
                AND to_regclass('outcomes') IS NOT NULL
                AND to_regclass('ingest_runs') IS NOT NULL
                AND to_regclass('review_sandboxes') IS NOT NULL
            """);
        cmd.Parameters.AddWithValue("tenant", Access.Tenant);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    public override void Dispose()
    {
        source?.Dispose();
        base.Dispose();
    }
}
