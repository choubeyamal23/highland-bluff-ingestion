using Highland.Domain;
using Highland.Storage;

namespace Highland.Api;

public sealed record CoverageRequest(string? MemberId, string? CareManager, string? StartsAt, string? EndsAt);

public static class CoverageEndpoints
{
    public static void MapCoverage(this WebApplication app)
    {
        app.MapPost("/admin/coverage", Assign);
        app.MapPost("/admin/coverage/history", History);
    }

    private static async Task<IResult> Assign(CoverageRequest request, HttpContext context, CancellationToken ct)
    {
        if (Canonical.Id(request.MemberId) is not { } id || Canonical.Text(request.CareManager) is not { } manager
            || Canonical.Instant(request.StartsAt) is not { } start || Canonical.Instant(request.EndsAt) is not { } end
            || end - start < TimeSpan.FromSeconds(1))
            return Results.BadRequest(new { error = "invalid_coverage" });

        var session = context.Store();
        await using var transaction = await session.BeginAsync(ct);
        await session.LockAsync(ct);
        var member = await MemberQueries.FindAsync(session, id, ct);
        if (member is null)
            return Results.NotFound();
        var overlaps = await session.ScalarAsync("""
            SELECT EXISTS (SELECT FROM coverage WHERE tenant = @tenant AND source_id = ANY(@ids)
                AND starts_at < @end AND ends_at > @start)
            """, ct, ("ids", member.State.Aliases), ("start", start), ("end", end));
        if (overlaps is true)
            return Results.Conflict(new { error = "overlapping_coverage" });

        var reference = Guid.NewGuid();
        await session.ExecuteAsync("""
            INSERT INTO coverage (tenant, reference, source_id, manager, starts_at, ends_at, actor)
            VALUES (@tenant, @ref, @id, @manager, @start, @end, @actor)
            """, ct, ("ref", reference), ("id", id), ("manager", manager), ("start", start), ("end", end));
        await session.AuditAsync("coverage", reference, "recorded", ct);
        await transaction.CommitAsync(ct);
        return Results.Json(new { reference }, statusCode: 201);
    }

    private static async Task<IResult> History(LookupRequest request, HttpContext context, CancellationToken ct)
    {
        if (Canonical.Id(request.MemberId) is not { } id)
            return Results.BadRequest(new { error = "invalid_member_id" });
        var session = context.Store();
        await using var snapshot = await session.ReadSnapshotAsync(ct);
        var member = await MemberQueries.FindAsync(session, id, ct);
        if (member is null)
            return Results.NotFound();
        var history = await session.QueryAsync("""
            SELECT reference, manager, starts_at, ends_at FROM coverage WHERE tenant = @tenant AND source_id = ANY(@ids)
            ORDER BY starts_at DESC, reference LIMIT 50
            """, r => new
            {
                Reference = r.GetGuid(0), CareManager = r.GetString(1),
                StartsAt = r.GetFieldValue<DateTimeOffset>(2), EndsAt = r.GetFieldValue<DateTimeOffset>(3)
            }, ct, ("ids", member.State.Aliases));
        await snapshot.CommitAsync(ct);
        return Results.Ok(history);
    }
}
