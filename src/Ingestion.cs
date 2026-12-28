using Highland.Domain;
using Highland.Feeds;
using Highland.Storage;

namespace Highland;

public sealed record IngestRequest(int? Page);

public sealed record IngestReport(
    string Status, string? Error, Guid? RunId = null, DateOnly? SnapshotDate = null, int? Page = null,
    int MemberRows = 0, int ClaimRows = 0, int NewMemberFacts = 0, int NewClaimFacts = 0,
    int Duplicates = 0, int Rejected = 0, int Changed = 0);

public sealed class Ingestion(Database database, Projection projection)
{
    public async Task<IngestReport> ImportAsync(Caller caller, Snapshot batch, int? page, CancellationToken ct)
    {
        if (page is <= 0 || !batch.Incomplete && page > batch.Pages)
            return new("rejected", "invalid_page");
        await using var session = await database.OpenAsync(caller, ct);
        await using var transaction = await session.BeginAsync(ct);
        if (!await session.LockAsync(false, ct))
            return new("rejected", "ingest_busy");
        if (page.HasValue && !batch.Incomplete && await session.ScalarAsync("""
            SELECT EXISTS (SELECT 1 FROM ingest_runs WHERE tenant = @tenant AND measure_year = @year
                AND snapshot_date = @date AND requested_page IS NULL AND status = 'completed')
            """, ct, ("date", batch.Date)) is not true)
            return new("rejected", "full_snapshot_required");

        var run = Guid.NewGuid();
        DateOnly? date = batch.Date == default ? null : batch.Date;
        await session.ExecuteAsync("""
            INSERT INTO ingest_runs (tenant, run_id, measure_year, snapshot_date, requested_page, status)
            VALUES (@tenant, @run, @year, @date, @page, 'running')
            """, ct, ("run", run), ("date", date), ("page", page));

        bool Selected(string feed, int number) => page is null || feed == HighlandExport.Members && page == number;
        var rows = batch.Facts.Where(f => Selected(f.Feed, f.Page)).ToArray();
        var issues = batch.Rejections.Where(r => r.Row == 0 || Selected(r.Feed, r.Page)).ToArray();
        var incompleteMembers = issues.Any(r => r.Row == 0 && r.Feed != HighlandExport.Claims);
        // Never publish a partial chain of member pages. A claims outage must not hide new revocations.
        var incoming = incompleteMembers ? [] : rows;
        var added = await InsertFactsAsync(session, run, incoming, ct);
        if (page is null && issues.Length == 0)
            await RecoverAsync(session, incoming, ct);
        foreach (var issue in issues)
            await QuarantineAsync(session, run, issue, ct);

        var changed = await projection.RefreshAsync(session, ct);
        var report = new IngestReport(
            batch.Incomplete ? "failed" : issues.Length > 0 ? "partial" : "completed",
            issues.FirstOrDefault()?.Reason, run, date, page,
            rows.Count(f => f.Feed == HighlandExport.Members) + issues.Count(i => i.Row > 0 && i.Feed == HighlandExport.Members),
            rows.Count(f => f.Feed == HighlandExport.Claims) + issues.Count(i => i.Row > 0 && i.Feed == HighlandExport.Claims),
            added.Count(f => f == HighlandExport.Members), added.Count(f => f == HighlandExport.Claims),
            incoming.Length - added.Count, issues.Length, changed);
        await session.ExecuteAsync("""
            UPDATE ingest_runs SET status = @status, finished_at = clock_timestamp(), error_code = @error,
                member_rows = @members, claim_rows = @claims, new_members = @new_members, new_claims = @new_claims,
                duplicates = @duplicates, rejected = @rejected, changed = @changed
            WHERE tenant = @tenant AND run_id = @run
            """, ct, ("status", report.Status), ("error", report.Error), ("members", report.MemberRows),
            ("claims", report.ClaimRows), ("new_members", report.NewMemberFacts), ("new_claims", report.NewClaimFacts),
            ("duplicates", report.Duplicates), ("rejected", report.Rejected), ("changed", changed), ("run", run));
        await session.AuditAsync("ingest", run, report.Status, ct);
        await transaction.CommitAsync(ct);
        return report;
    }

    private static Task<List<string>> InsertFactsAsync(TenantSession session, Guid run, Evidence[] rows,
        CancellationToken ct) => session.QueryAsync("""
            INSERT INTO evidence (tenant, run_id, feed, fingerprint, source_id, page, position, body)
            SELECT @tenant, @run, feed, hash, id, page, pos, body::jsonb
            FROM unnest(@feeds, @hashes, @ids, @pages, @positions, @bodies) AS x(feed, hash, id, page, pos, body)
            ON CONFLICT (tenant, feed, fingerprint) DO NOTHING RETURNING feed
            """, r => r.GetString(0), ct, ("run", run), ("feeds", rows.Select(e => e.Feed).ToArray()),
            ("hashes", rows.Select(e => e.Hash).ToArray()), ("ids", rows.Select(e => e.MemberId).ToArray()),
            ("pages", rows.Select(e => e.Page).ToArray()), ("positions", rows.Select(e => e.Row).ToArray()),
            ("bodies", rows.Select(e => e.Body).ToArray()));

    private static Task QuarantineAsync(TenantSession session, Guid run, Rejection issue, CancellationToken ct) =>
        session.ExecuteAsync("""
            INSERT INTO quarantine (tenant, feed, fingerprint, source_id, reason, page, position, payload, run_id)
            VALUES (@tenant, @feed, @hash, @source, @reason, @page, @pos, @payload, @run)
            ON CONFLICT (tenant, feed, fingerprint) DO UPDATE
            SET last_seen = now(), recovered_at = NULL, run_id = EXCLUDED.run_id
            """, ct, ("run", run), ("feed", issue.Feed), ("hash", Canonical.Fingerprint(issue)),
            ("source", issue.MemberId), ("reason", issue.Reason), ("page", issue.Page),
            ("pos", issue.Row), ("payload", issue.Payload));

    private static Task RecoverAsync(TenantSession session, Evidence[] verified, CancellationToken ct) =>
        session.ExecuteAsync("""
            UPDATE quarantine q SET recovered_at = now()
            WHERE tenant = @tenant AND recovered_at IS NULL AND
                (position = 0 OR EXISTS (
                    SELECT 1 FROM unnest(@feeds, @ids, @pages, @positions) AS ok(feed, id, page, pos)
                    WHERE ok.feed = q.feed AND (ok.id = q.source_id OR
                        (q.source_id IS NULL AND q.page = ok.page AND q.position = ok.pos))))
            """, ct, ("feeds", verified.Select(e => e.Feed).ToArray()), ("ids", verified.Select(e => e.MemberId).ToArray()),
            ("pages", verified.Select(e => e.Page).ToArray()), ("positions", verified.Select(e => e.Row).ToArray()));
}
