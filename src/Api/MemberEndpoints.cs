using Highland.Domain;
using Highland.Storage;

namespace Highland.Api;

public sealed record LookupRequest(string? MemberId);
public sealed record PrecontactRequest(string? MemberId, Guid? VersionId);
public sealed record SearchRequest(string? Term, int? Limit, string? After);
public sealed record RankCursor(int Score, string? MemberId);
public sealed record WorklistRequest(string? CareManager, bool? Unassigned, string? Language, int? Limit, RankCursor? After);

public static class MemberEndpoints
{
    private const int PageSize = 50;

    public static void MapMembers(this WebApplication app)
    {
        app.MapPost("/members/lookup", Lookup);
        app.MapPost("/members/search", Search);
        app.MapPost("/worklist", Worklist);
        app.MapPost("/precontact", Precontact);
        app.MapGet("/managers", Managers);
    }

    private static async Task<IResult> Lookup(LookupRequest request, HttpContext context, Database db, Policy policy,
        CancellationToken ct)
    {
        if (Canonical.Id(request.MemberId) is not { } id)
            return Results.BadRequest(new { error = "invalid_member_id" });
        await using var session = await db.OpenAsync(context.Caller(), ct);
        var row = await MemberQueries.FindAsync(session, id, ct);
        return row is null ? Results.NotFound() : Results.Ok(new Detail(row, policy, DateTimeOffset.UtcNow));
    }

    private static async Task<IResult> Search(SearchRequest request, HttpContext context, Database db, Policy policy,
        CancellationToken ct)
    {
        var limit = request.Limit ?? PageSize;
        var after = Canonical.Id(request.After);
        if (limit is < 1 or > PageSize || request.After is not null && after is null
            || Canonical.Text(request.Term) is not { } term)
            return Results.BadRequest(new { error = "invalid_search" });

        await using var session = await db.OpenAsync(context.Caller(), ct);
        var rows = await MemberQueries.SearchAsync(session, term, after, limit + 1, ct);
        var now = DateTimeOffset.UtcNow;
        return Results.Ok(new
        {
            items = rows.Take(limit).Select(row => new Summary(row, policy, now)),
            next = rows.Count > limit ? rows[limit - 1].State.MemberId : null
        });
    }

    private static async Task<IResult> Worklist(WorklistRequest request, HttpContext context, Database db,
        Policy policy, CancellationToken ct)
    {
        var limit = request.Limit ?? PageSize;
        var manager = Canonical.Text(request.CareManager);
        var language = Canonical.Language(request.Language);
        var after = Canonical.Id(request.After?.MemberId);
        if (limit is < 1 or > PageSize || request.CareManager is not null && (manager is null || request.Unassigned == true)
            || request.Language is not null && language is null
            || request.After is not null && (after is null || request.After.Score is < 1 or > 2))
            return Results.BadRequest(new { error = "invalid_worklist_filter" });

        await using var session = await db.OpenAsync(context.Caller(), ct);
        var rows = await MemberQueries.WorklistAsync(session, manager, request.Unassigned, language, request.After?.Score,
            after, limit + 1, ct);
        var now = DateTimeOffset.UtcNow;
        return Results.Ok(new
        {
            items = rows.Take(limit).Select(row => new Summary(row, policy, now)),
            next = rows.Count > limit ? new RankCursor(rows[limit - 1].State.Score, rows[limit - 1].State.MemberId) : null
        });
    }

    private static async Task<IResult> Precontact(PrecontactRequest request, HttpContext context, Database db,
        Policy policy, CancellationToken ct)
    {
        if (Canonical.Id(request.MemberId) is not { } id)
            return Results.BadRequest(new { error = "invalid_member_id" });
        await using var session = await db.OpenAsync(context.Caller(), ct);
        var row = await MemberQueries.FindAsync(session, id, ct);
        if (row is null)
            return Results.NotFound();
        var now = DateTimeOffset.UtcNow;
        var reason = row.State.PhoneBlock(now, policy);
        if (request.VersionId.HasValue && request.VersionId != row.VersionId)
            reason ??= "stale_version";
        return Results.Ok(new
        {
            allowed = reason is null,
            reason = reason ?? "phone_permitted",
            channel = "phone",
            checked_at = now,
            row.VersionId,
            phone = reason is null ? row.State.Phone : null
        });
    }

    private static async Task<IResult> Managers(HttpContext context, Database db, CancellationToken ct)
    {
        await using var session = await db.OpenAsync(context.Caller(), ct);
        var groups = await session.QueryAsync("""
            SELECT manager, count(*) FROM routed_members
            WHERE tenant = @tenant AND measure_year = @year AND listed
            GROUP BY manager ORDER BY manager NULLS LAST
            """, r => new { care_manager = r.IsDBNull(0) ? null : r.GetString(0), listed = r.GetInt64(1) }, ct);
        return Results.Ok(groups);
    }

    private class Summary(CurrentMember row, Policy policy, DateTimeOffset now)
    {
        public string MemberId => row.State.MemberId;
        public Guid VersionId => row.VersionId;
        public string? FirstName => row.State.FirstName;
        public string? LastName => row.State.LastName;
        public string? CareManager => row.Manager;
        public bool Unassigned => row.Manager is null;
        public bool RoutingConflict => row.RoutingConflict;
        public string? PreferredLanguage => row.State.PreferredLanguage;
        public bool LanguageSupportRequired => row.State.LanguageSupport;
        public int Score => row.State.Score;
        public string[] OpenGaps => row.State.Gaps.Open;
        public Consent? OutreachConsent => row.State.Consent;
        public Enrollment? EnrollmentStatus => row.State.Enrollment;
        public DateTimeOffset? LastContactAt => row.State.LastContact?.At;
        public Disposition? LastContactOutcome => row.State.LastContact?.Outcome;
        public bool Listed => row.State.Listed;
        public string? PhoneBlock => row.State.PhoneBlock(now, policy);
        public string[] Holds => row.State.Holds;
        public string[] ReviewReasons => row.State.ReviewReasons;
    }

    private sealed class Detail(CurrentMember row, Policy policy, DateTimeOffset now) : Summary(row, policy, now)
    {
        public string[] Aliases { get; } = row.State.Aliases;
        public int? BirthYear { get; } = row.State.BirthYear;
        public string? Sex { get; } = row.State.Sex;
        public int? RiskTier { get; } = row.State.RiskTier;
        public string? BaseCareManager { get; } = row.State.CareManager;
        public string[] ClosedGaps { get; } = row.State.Gaps.Evidence.Where(g => g.ClosedBy.Length > 0)
            .Select(g => g.Measure).ToArray();
    }
}
