using System.Data;
using Npgsql;

namespace Highland.Storage;

public sealed class TenantSession(NpgsqlConnection connection, Caller caller, int year) : IAsyncDisposable
{
    public Caller Caller => caller;
    public Task<NpgsqlTransaction> BeginAsync(CancellationToken ct) => connection.BeginTransactionAsync(ct).AsTask();

    public async Task<NpgsqlTransaction> ReadSnapshotAsync(CancellationToken ct)
    {
        var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await ExecuteAsync("SET TRANSACTION READ ONLY", ct);
        return transaction;
    }

    public Task LockAsync(CancellationToken ct) =>
        ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended(@tenant, 0))", ct);

    // Imports span a short committed run marker and a separate atomic business transaction.
    public async Task<bool> TryLockImportAsync(CancellationToken ct) =>
        await ScalarAsync("SELECT pg_try_advisory_lock(hashtextextended(@tenant, 0))", ct) is true;

    public async Task UnlockImportAsync()
    {
        if (connection.State == ConnectionState.Open)
            await ExecuteAsync("SELECT pg_advisory_unlock(hashtextextended(@tenant, 0))", CancellationToken.None);
    }

    private NpgsqlCommand Command(string sql, (string Name, object? Value)[] args)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("tenant", caller.Tenant);
        command.Parameters.AddWithValue("actor", caller.Actor);
        command.Parameters.AddWithValue("year", year);
        foreach (var (name, value) in args)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> map,
        CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var cmd = Command(sql, args);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct))
            rows.Add(map(reader));
        return rows;
    }

    public async Task<object?> ScalarAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var cmd = Command(sql, args);
        return await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<int> ExecuteAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var cmd = Command(sql, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task AuditAsync(string action, Guid reference, string result, CancellationToken ct) =>
        ExecuteAsync("""
            INSERT INTO audit (tenant, actor, action, reference, result)
            VALUES (@tenant, @actor, @action, @reference, @result)
            """, ct, ("action", action), ("reference", reference), ("result", result));

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
