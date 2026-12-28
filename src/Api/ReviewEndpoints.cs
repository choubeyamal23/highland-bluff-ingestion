using System.Text.Json;
using Highland.Domain;
using Highland.Storage;

namespace Highland.Api;

public sealed record ReviewFilter(bool? Safety, int? Offset, int? Limit);
public sealed record ReviewAction(string? MemberId, Guid? VersionId, string? Reason);
public sealed record IdentityAction(string? MemberId, string? OtherId, Guid? VersionId,
    Guid? OtherVersionId, string? Decision);

public static class ReviewEndpoints
{
    public static void MapReviews(this WebApplication app)
    {
        app.MapPost("/admin/reviews", Queue);
        app.MapPost("/admin/reviews/acknowledge", Acknowledge);
        app.MapPost("/admin/identity", DecideIdentity);
        app.MapPost("/admin/confirm-safety", ConfirmSafety);
    }

    private static async Task<IResult> Queue(ReviewFilter filter, HttpContext context, Database db, CancellationToken ct)
    {
        var limit = filter.Limit ?? 50;
        var offset = filter.Offset ?? 0;
        if (limit is < 1 or > 50 || offset is < 0 or > 1_000_000)
            return Results.BadRequest(new { error = "invalid_page" });
        await using var session = await db.OpenAsync(context.Caller(), ct);
        var now = DateTimeOffset.UtcNow;
        var rows = await session.QueryAsync("""
            SELECT r.reason, r.safety, r.opened_at, m.version_id, v.body::text
            FROM reviews r JOIN members m USING (tenant, measure_year, member_id)
            JOIN member_versions v ON v.tenant = m.tenant AND v.version_id = m.version_id
            WHERE r.tenant = @tenant AND r.measure_year = @year
                AND (@safety::boolean IS NULL OR r.safety = @safety)
            ORDER BY r.safety DESC, r.opened_at, r.member_id, r.reason LIMIT @take OFFSET @offset
            """, r =>
        {
            var reason = r.GetString(0);
            var safety = r.GetBoolean(1);
            var opened = r.GetFieldValue<DateTimeOffset>(2);
            var due = ReviewClock.DueAt(opened, safety);
            var state = JsonSerializer.Deserialize<MemberState>(r.GetString(4))!;
            return new
            {
                state.MemberId, state.Aliases, state.PossibleMatches, VersionId = r.GetGuid(3),
                reason, safety, OnHold = state.Holds.Contains(reason), OpenedAt = opened, DueAt = due,
                Owner = "practice_staff", Overdue = due <= now, EscalateTo = due <= now ? "practice_lead" : null,
                ConsentLead = reason is "consent_review" or "safety_confirmation" ? "Mateo" : null
            };
        }, ct, ("safety", filter.Safety), ("take", limit + 1), ("offset", offset));
        return Results.Ok(new { items = rows.Take(limit), next_offset = rows.Count > limit ? offset + limit : (int?)null });
    }

    private static async Task<IResult> DecideIdentity(IdentityAction request, HttpContext context, Database db,
        Projection projection, CancellationToken ct)
    {
        if (Canonical.Id(request.MemberId) is not { } id || Canonical.Id(request.OtherId) is not { } other
            || id == other || request.Decision is not ("link" or "separate")
            || request.VersionId is null || request.OtherVersionId is null)
            return Results.BadRequest(new { error = "invalid_identity_request" });
        var pair = Pair.Of(id, other);
        var link = request.Decision == "link";
        await using var session = await db.OpenAsync(context.Caller(), ct);
        await using var transaction = await session.BeginAsync(ct);
        await session.LockAsync(true, ct);
        var a = await MemberQueries.FindAsync(session, id, ct);
        var b = await MemberQueries.FindAsync(session, other, ct);
        if (a is null || b is null)
            return Results.NotFound();
        if (request.VersionId != a.VersionId || request.OtherVersionId != b.VersionId)
            return Results.Conflict(new { error = "stale_version" });
        var prior = await session.ScalarAsync("""
            SELECT linked FROM current_identity WHERE tenant = @tenant AND left_id = @left AND right_id = @right
            """, ct, ("left", pair.Left), ("right", pair.Right));
        if (a.VersionId != b.VersionId && !a.State.PossibleMatches.Contains(other) && prior is null)
            return Results.Conflict(new { error = "not_a_candidate_pair" });
        if (link && await session.ScalarAsync("""
            SELECT EXISTS (SELECT FROM current_identity WHERE tenant = @tenant AND linked
                AND (left_id IN (@left, @right) OR right_id IN (@left, @right))
                AND (left_id, right_id) <> (@left, @right))
            """, ct, ("left", pair.Left), ("right", pair.Right)) is true)
            return Results.Conflict(new { error = "overlapping_identity" });

        var reference = Guid.NewGuid();
        await session.ExecuteAsync("""
            INSERT INTO identity_decisions (tenant, reference, left_id, right_id, linked, actor)
            VALUES (@tenant, @ref, @left, @right, @linked, @actor)
            """, ct, ("ref", reference), ("left", pair.Left), ("right", pair.Right), ("linked", link));
        var changed = await projection.RefreshAsync(session, ct);
        var result = await MemberQueries.FindAsync(session, id, ct);
        // Manual selection disambiguates admissible candidates; it cannot bypass the comparison key.
        if (result is null || result.State.Aliases.Contains(other) != link)
            return Results.Conflict(new { error = "unsupported_identity_change" });
        await session.AuditAsync("identity", reference, request.Decision, ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(new { reference, changed });
    }

    private static async Task<IResult> Acknowledge(ReviewAction request, HttpContext context, Database db, CancellationToken ct)
    {
        if (Canonical.Id(request.MemberId) is not { } id || request.VersionId is null
            || Canonical.Text(request.Reason) is not { } reason)
            return Results.BadRequest(new { error = "invalid_review" });
        await using var session = await db.OpenAsync(context.Caller(), ct);
        await using var transaction = await session.BeginAsync(ct);
        await session.LockAsync(true, ct);
        var member = await MemberQueries.FindAsync(session, id, ct);
        if (member is null)
            return Results.NotFound();
        if (request.VersionId != member.VersionId)
            return Results.Conflict(new { error = "stale_version" });
        var removed = await session.ExecuteAsync("""
            DELETE FROM reviews WHERE tenant = @tenant AND measure_year = @year
                AND member_id = @id AND reason = @reason AND NOT safety
            """, ct, ("id", member.State.MemberId), ("reason", reason));
        if (removed != 1)
            return Results.Conflict(new { error = "not_an_open_routine_review" });
        var reference = Guid.NewGuid();
        await session.ExecuteAsync("""
            INSERT INTO review_acknowledgments (tenant, reference, version_id, reason, actor)
            VALUES (@tenant, @ref, @version, @reason, @actor)
            """, ct, ("ref", reference), ("version", member.VersionId), ("reason", reason));
        await session.AuditAsync("routine_review", reference, "acknowledged", ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(new { reference });
    }

    private static async Task<IResult> ConfirmSafety(ReviewAction request, HttpContext context, Database db,
        Projection projection, CancellationToken ct)
    {
        if (context.Caller().Actor != Access.SafetyLead)
            return Results.StatusCode(403);
        if (Canonical.Id(request.MemberId) is not { } id || request.VersionId is null || request.Reason != "safety_confirmation")
            return Results.BadRequest(new { error = "invalid_review" });
        await using var session = await db.OpenAsync(context.Caller(), ct);
        await using var transaction = await session.BeginAsync(ct);
        await session.LockAsync(true, ct);
        var row = await MemberQueries.FindAsync(session, id, ct);
        if (row is null)
            return Results.NotFound();
        if (request.VersionId != row.VersionId)
            return Results.Conflict(new { error = "stale_version" });
        if (row.State.SafetyBasis is not { } basis || !row.State.Holds.Contains("safety_confirmation")
            || row.State.Consent != Consent.Granted || row.State.Enrollment is null or Enrollment.Deceased)
            return Results.Conflict(new { error = "explicit_safe_evidence_required" });

        var reference = Guid.NewGuid();
        await session.ExecuteAsync("""
            INSERT INTO safety_confirmations (tenant, basis, reference, actor)
            VALUES (@tenant, @basis, @ref, @actor)
            """, ct, ("basis", basis), ("ref", reference));
        await projection.RefreshAsync(session, ct);
        await session.AuditAsync("safety_review", reference, "confirmed", ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(new { reference });
    }
}
