using Highland.Domain;
using Highland.Storage;
using Npgsql;

namespace Highland;

public sealed class Database(IConfiguration configuration, Policy policy) : BackgroundService
{
    private readonly NpgsqlDataSource? source = Configure(configuration);
    private volatile bool migrated;

    public NpgsqlDataSource Source => source ?? throw new InvalidOperationException("database_unconfigured");
    public bool Initialized => migrated;
    public async Task<TenantSession> OpenAsync(Caller caller, CancellationToken ct) =>
        new(await Source.OpenConnectionAsync(ct), caller, policy.Year);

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
                await MigrateAsync(stoppingToken);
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

    private async Task MigrateAsync(CancellationToken ct)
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
        await transaction.CommitAsync(ct);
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
