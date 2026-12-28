using Highland.Domain;
using Highland.Storage;

namespace Highland.Api;

public sealed record OutcomeRequest(string? MemberId, Guid? IdempotencyKey, Disposition? Outcome,
    string? OccurredAt, Guid? VersionId);
public sealed record OutcomeCursor(string? OccurredAt, Guid? EntryId);
public sealed record HistoryRequest(string? MemberId, int? Limit, OutcomeCursor? After);

public static class OutcomeEndpoints
{
    public static void MapOutcomes(this WebApplication app)
    {
        app.MapPost("/outcomes", Write);
        app.MapPost("/outcomes/history", History);
    }

    private static async Task<IResult> Write(OutcomeRequest request, HttpContext context,
        Projection projection, CancellationToken ct)
    {
        if (Canonical.Id(request.MemberId) is not { } id
            || request.IdempotencyKey is not { } key || key == Guid.Empty
            || request.Outcome is not { } outcome || !Enum.IsDefined(outcome)
            || Canonical.Instant(request.OccurredAt) is not { } instant
            || instant.Year < 1900 || instant > DateTimeOffset.UtcNow.AddMinutes(5))
            return Results.BadRequest(new { error = "invalid_outcome" });

        // PostgreSQL stores instants at microsecond precision.
        var occurred = instant.AddTicks(-(instant.Ticks % 10));
        var hash = Canonical.Fingerprint(new { id, outcome, occurred, request.VersionId });
        var session = context.Store();
        await using var transaction = await session.BeginAsync(ct);
        await session.LockAsync(ct);
        var existing = (await session.QueryAsync("""
            SELECT entry_id, fingerprint FROM outcomes WHERE tenant = @tenant AND idempotency_key = @key
            """, r => new { EntryId = r.GetGuid(0), Hash = r.GetString(1) }, ct, ("key", key))).SingleOrDefault();
        if (existing is not null)
            return existing.Hash == hash
                ? Results.Ok(new { status = "replayed", existing.EntryId })
                : Results.Conflict(new { error = "idempotency_conflict" });

        var current = await MemberQueries.FindAsync(session, id, ct);
        if (current is null)
            return Results.NotFound();
        var phone = current.State.Phone;
        if (request.VersionId is { } version && version != current.VersionId)
        {
            // A delayed report belongs to the number seen before the call, not its replacement.
            var prior = await session.QueryAsync("""
                SELECT body->>'Phone' FROM member_versions
                WHERE tenant = @tenant AND version_id = @version AND jsonb_exists(body->'Aliases', @id)
                """, r => r.IsDBNull(0) ? null : r.GetString(0), ct, ("version", version), ("id", id));
            if (prior.Count == 0)
                return Results.NotFound();
            phone = prior.Single();
        }

        var entry = Guid.NewGuid();
        await session.ExecuteAsync("""
            INSERT INTO outcomes (tenant, entry_id, idempotency_key, fingerprint, source_id,
                disposition, occurred_at, phone, actor)
            VALUES (@tenant, @entry, @key, @hash, @id, @outcome, @occurred, @phone, @actor)
            """, ct, ("entry", entry), ("key", key), ("hash", hash), ("id", id),
            ("outcome", outcome.ToString()), ("occurred", occurred), ("phone", phone));
        await projection.RefreshAsync(session, ct);
        await session.AuditAsync("outcome", entry, "recorded", ct);
        await transaction.CommitAsync(ct);
        return Results.Json(new { status = "recorded", entry_id = entry }, statusCode: 201);
    }

    private static async Task<IResult> History(HistoryRequest request, HttpContext context, CancellationToken ct)
    {
        var limit = request.Limit ?? 50;
        var after = Canonical.Instant(request.After?.OccurredAt);
        if (Canonical.Id(request.MemberId) is not { } id || limit is < 1 or > 50
            || request.After is not null && (after is null || request.After.EntryId is null || request.After.EntryId == Guid.Empty))
            return Results.BadRequest(new { error = "invalid_history_filter" });
        var session = context.Store();
        await using var snapshot = await session.ReadSnapshotAsync(ct);
        var row = await MemberQueries.FindAsync(session, id, ct);
        if (row is null)
            return Results.NotFound();
        var history = await session.QueryAsync("""
            SELECT entry_id, disposition, occurred_at, recorded_at FROM outcomes
            WHERE tenant = @tenant AND source_id = ANY(@ids)
              AND (@after::timestamptz IS NULL OR (occurred_at, entry_id) < (@after, @key::uuid))
            ORDER BY occurred_at DESC, entry_id DESC LIMIT @take
            """, r => new
            {
                EntryId = r.GetGuid(0),
                Outcome = Enum.Parse<Disposition>(r.GetString(1)),
                OccurredAt = r.GetFieldValue<DateTimeOffset>(2),
                RecordedAt = r.GetFieldValue<DateTimeOffset>(3)
            }, ct, ("ids", row.State.Aliases), ("after", after), ("key", request.After?.EntryId), ("take", limit + 1));
        await snapshot.CommitAsync(ct);
        return Results.Ok(new
        {
            items = history.Take(limit),
            next = history.Count > limit ? new { history[limit - 1].OccurredAt, history[limit - 1].EntryId } : null
        });
    }
}
