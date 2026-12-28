using Highland.Domain;
using Highland.Feeds;
using Highland.Storage;

namespace Highland.Api;

public static class Operations
{
    public static void MapOperations(this WebApplication app)
    {
        app.MapPost("/ingest", Import).Produces<IngestReport>().Produces<IngestReport>(422);
        app.MapGet("/admin/status", async (HttpContext context, CancellationToken ct) =>
        {
            return Results.Content(await Status.ReadAsync(context.Store(), ct), "application/json");
        });
        app.MapGet("/admin/audit", Audit);
        app.MapGet("/admin/quarantine", Quarantine);
        app.MapPost("/admin/provenance", Provenance);
    }

    private static async Task<IResult> Import(IngestRequest? request, HttpContext context, FixtureFeed bundled,
        [FromKeyedServices("operator")] FixtureFeed operatorFeed, Ingestion ingestion, Cutover cutover, CancellationToken ct)
    {
        var demo = context.Store().Caller.Actor == Access.Demo;
        if (!demo && cutover.Paused)
            return Results.Conflict(new { error = "ingest_paused" });
        var defaultMode = demo ? ExportMode.Both : cutover.Default;
        var mode = request?.Version ?? (request?.Page is null ? defaultMode : ExportMode.V1);
        if (!demo && !cutover.V1Enabled && mode != ExportMode.V2)
            return Results.Conflict(new { error = "v1_disabled" });
        if (request?.Page is not null && mode != ExportMode.V1)
            return Results.BadRequest(new { error = "invalid_page" });
        var feed = demo ? bundled : operatorFeed;
        var report = await ingestion.ImportScopedAsync(context.Store(), await feed.ReadAsync(ct, mode), request?.Page, ct);
        var status = report.Status switch
        {
            "completed" => 200,
            "rejected" when report.Error == "demo_fixtures_unavailable" => 503,
            "rejected" => report.Error == "invalid_page" ? 400 : 409,
            _ => 422
        };
        return Results.Json(report, statusCode: status);
    }

    private static async Task<IResult> Audit(HttpContext context, CancellationToken ct)
    {
        var audit = await context.Store().QueryAsync("""
            SELECT tenant, actor, action, reference, result, recorded_at FROM audit
            WHERE tenant = @tenant ORDER BY sequence DESC LIMIT 100
            """, r => new
            {
                Tenant = r.GetString(0), Actor = r.GetString(1), Action = r.GetString(2),
                Reference = r.GetGuid(3), Result = r.GetString(4), RecordedAt = r.GetFieldValue<DateTimeOffset>(5)
            }, ct);
        return Results.Ok(audit);
    }

    private static async Task<IResult> Quarantine(HttpContext context, CancellationToken ct)
    {
        var issues = await context.Store().QueryAsync("""
            SELECT reference, feed, reason, first_seen, last_seen, run_id, source_id IS NOT NULL, legacy_review_required
            FROM quarantine WHERE tenant = @tenant AND recovered_at IS NULL
            ORDER BY first_seen, reference LIMIT 100
            """, r => new
            {
                Reference = r.GetGuid(0), Feed = r.GetString(1), Reason = r.GetString(2),
                FirstSeen = r.GetFieldValue<DateTimeOffset>(3), LastSeen = r.GetFieldValue<DateTimeOffset>(4),
                RunId = r.GetGuid(5), Scope = r.GetBoolean(6) ? "alias" : "feed", LegacyReviewRequired = r.GetBoolean(7)
            }, ct);
        return Results.Ok(issues);
    }

    private static async Task<IResult> Provenance(LookupRequest request, HttpContext context, CancellationToken ct)
    {
        if (Canonical.Id(request.MemberId) is not { } id)
            return Results.BadRequest(new { error = "invalid_member_id" });
        var session = context.Store();
        await using var snapshot = await session.ReadSnapshotAsync(ct);
        var current = await MemberQueries.FindAsync(session, id, ct);
        if (current is null)
            return Results.NotFound();
        var member = current.State;
        var sources = await session.QueryAsync("""
            SELECT feed, source_id, fingerprint, run_id, page, position, body->>'EffectiveAt',
                body->>'ServiceDate', body->>'ReceivedDate', body->>'Code', schema_version
            FROM evidence WHERE tenant = @tenant AND source_id = ANY(@ids)
            ORDER BY feed, source_id, fingerprint LIMIT 200
            """, r => new
            {
                Feed = r.GetString(0), Alias = r.GetString(1), Hash = r.GetString(2), RunId = r.GetGuid(3),
                Page = r.GetInt32(4), Row = r.GetInt32(5), EffectiveAt = r.IsDBNull(6) ? null : r.GetString(6),
                ServiceDate = r.IsDBNull(7) ? null : r.GetString(7), ReceivedDate = r.IsDBNull(8) ? null : r.GetString(8),
                Code = r.IsDBNull(9) ? null : r.GetString(9), SchemaVersion = r.GetInt16(10)
            }, ct, ("ids", member.Aliases));
        var outcomes = await session.QueryAsync("""
            SELECT source_id, occurred_at, disposition, phone, entry_id FROM outcomes
            WHERE tenant = @tenant AND source_id = ANY(@ids) ORDER BY occurred_at DESC, entry_id LIMIT 200
            """, r => new { EntryId = r.GetGuid(4), Hash = Canonical.Fingerprint(Projection.ReadOutcome(r)) },
            ct, ("ids", member.Aliases));
        var decisions = await session.QueryAsync("""
            SELECT reference, linked, recorded_at FROM identity_decisions
            WHERE tenant = @tenant AND (left_id = ANY(@ids) OR right_id = ANY(@ids))
            ORDER BY sequence DESC LIMIT 50
            """, r => new { Reference = r.GetGuid(0), Linked = r.GetBoolean(1), At = r.GetFieldValue<DateTimeOffset>(2) },
            ct, ("ids", member.Aliases));
        await snapshot.CommitAsync(ct);
        return Results.Ok(new
        {
            current.VersionId, member.Aliases, member.PossibleMatches, FieldSources = member.Sources,
            GapEvidence = member.Gaps.Evidence, sources, outcomes, decisions
        });
    }
}
