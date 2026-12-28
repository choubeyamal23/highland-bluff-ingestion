using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;
using Highland.Storage;
using Npgsql;

namespace Highland;

public sealed record IngestRequest(int? Page);

public sealed record IngestReport(
    string Status, string? Error, Guid? RunId = null, DateOnly? SnapshotDate = null, int? Page = null,
    int MemberRows = 0, int ClaimRows = 0, int NewMemberFacts = 0, int NewClaimFacts = 0,
    int Duplicates = 0, int Rejected = 0, int Changed = 0);

public sealed class Ingestion(Database database, Projection projection, SafetyEvidence safety)
{
    public async Task<IngestReport> ImportAsync(Caller caller, Snapshot batch, int? page, CancellationToken ct)
    {
        await using var session = await database.OpenAsync(caller, ct);
        return await ImportScopedAsync(session, batch, page, ct);
    }

    internal async Task<IngestReport> ImportScopedAsync(TenantSession session, Snapshot batch, int? page, CancellationToken ct)
    {
        if (session.Caller.Actor == Access.Demo && !batch.PublicFixture)
            return new("rejected", "demo_fixtures_unavailable");
        if (page is <= 0 || !batch.Incomplete && page > batch.Pages)
            return new("rejected", "invalid_page");
        if (!await session.TryLockImportAsync(ct))
            return new("rejected", "ingest_busy");
        var run = Guid.NewGuid();
        DateOnly? date = batch.Date == default ? null : batch.Date;
        try
        {
            if (page.HasValue && await session.ScalarAsync("""
                SELECT EXISTS (SELECT 1 FROM ingest_runs WHERE tenant = @tenant AND measure_year = @year
                    AND snapshot_date = @date AND requested_page IS NULL AND status = 'completed')
                """, ct, ("date", batch.Date)) is not true)
                return new("rejected", "full_snapshot_required");

            await session.ExecuteAsync("""
                UPDATE ingest_runs SET status = 'failed', error_code = 'interrupted', finished_at = clock_timestamp()
                WHERE tenant = @tenant AND status = 'running';
                INSERT INTO ingest_runs (tenant, run_id, measure_year, snapshot_date, requested_page, status)
                VALUES (@tenant, @run, @year, @date, @page, 'running')
                """, ct, ("run", run), ("date", date), ("page", page));
            return await ApplyAsync(session, run, batch, page, date, ct);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException
            or JsonException or OperationCanceledException)
        {
            // ApplyAsync has rolled back. Don't overwrite a commit whose acknowledgment was lost.
            using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var code = ex is OperationCanceledException ? "interrupted" : "projection_failed";
            await session.ExecuteAsync("""
                UPDATE ingest_runs SET status = 'failed', error_code = @code, finished_at = clock_timestamp()
                WHERE tenant = @tenant AND run_id = @run AND status = 'running'
                """, finish.Token, ("run", run), ("code", code));
            throw;
        }
        finally
        {
            await session.UnlockImportAsync();
        }
    }

    private async Task<IngestReport> ApplyAsync(TenantSession session, Guid run, Snapshot batch,
        int? page, DateOnly? date, CancellationToken ct)
    {
        await using var transaction = await session.BeginAsync(ct);
        bool Selected(string feed, int number) => page is null || feed == HighlandExport.Members && page == number;
        var rows = batch.Facts.Where(f => Selected(f.Feed, f.Page)).ToArray();
        var issues = batch.Rejections.ToArray();
        // A failed chain cannot publish positive facts, including on a single-page replay.
        var incoming = batch.Incomplete ? [] : rows;
        var added = await InsertFactsAsync(session, run, incoming, ct);
        var omitted = batch.Facts.Where(f => f.Feed == HighlandExport.Members &&
            (batch.Incomplete || page.HasValue && f.Page != page)).ToArray();
        var known = omitted.Length == 0 ? [] : await session.QueryAsync("""
            SELECT fingerprint FROM evidence WHERE tenant = @tenant AND feed = 'members' AND fingerprint = ANY(@hashes)
            """, r => r.GetString(0), ct, ("hashes", omitted.Select(f => f.Hash).ToArray()));
        var retained = known.ToHashSet();
        var restrictions = safety.Extract(batch, omitted.Where(f => !retained.Contains(f.Hash))).ToArray();
        if (restrictions.Length > 0)
            await InsertFactsAsync(session, run, restrictions, ct);
        if (page is null && issues.Length == 0)
            await RecoverAsync(session, batch.Date, incoming, ct);
        foreach (var issue in issues)
            await QuarantineAsync(session, run, date, issue, ct);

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

    private static Task QuarantineAsync(TenantSession session, Guid run, DateOnly? date, Rejection issue, CancellationToken ct) =>
        session.ExecuteAsync("""
            INSERT INTO quarantine (tenant, feed, fingerprint, source_id, reason, page, position, payload, run_id)
            VALUES (@tenant, @feed, @hash, @source, @reason, @page, @pos, @payload, @run)
            ON CONFLICT (tenant, feed, fingerprint) DO UPDATE
            SET last_seen = now(), recovered_at = NULL, run_id = EXCLUDED.run_id
            """, ct, ("run", run), ("feed", issue.Feed), ("hash", Canonical.Fingerprint(new { date, issue })),
            ("source", issue.MemberId), ("reason", issue.Reason), ("page", issue.Page),
            ("pos", issue.Row), ("payload", issue.Payload));

    private static Task RecoverAsync(TenantSession session, DateOnly date, Evidence[] verified, CancellationToken ct) =>
        session.ExecuteAsync("""
            WITH corrected AS (
                SELECT feed, id, page, pos,
                    (body::jsonb->>'Consent' IS NOT NULL AND body::jsonb->>'Enrollment' IS NOT NULL) AS explicit_safety
                FROM unnest(@feeds, @ids, @pages, @positions, @bodies) AS ok(feed, id, page, pos, body)
            )
            UPDATE quarantine q SET recovered_at = now() FROM ingest_runs failed
            WHERE q.tenant = @tenant AND q.recovered_at IS NULL AND NOT q.legacy_review_required
                AND failed.tenant = q.tenant AND failed.run_id = q.run_id
                AND @date >= coalesce(failed.snapshot_date,
                    (SELECT max(snapshot_date) FROM ingest_runs WHERE tenant = @tenant))
                AND CASE WHEN q.position = 0 THEN
                    q.feed = 'claims' OR (SELECT bool_and(explicit_safety) FROM corrected WHERE feed = 'members')
                ELSE EXISTS (
                    SELECT 1 FROM corrected ok WHERE ok.feed = q.feed
                        AND (ok.feed <> 'members' OR ok.explicit_safety)
                        AND (ok.id = q.source_id OR (q.source_id IS NULL AND q.page = ok.page AND q.position = ok.pos)))
                END
            """, ct, ("date", date), ("feeds", verified.Select(e => e.Feed).ToArray()),
            ("ids", verified.Select(e => e.MemberId).ToArray()), ("pages", verified.Select(e => e.Page).ToArray()),
            ("positions", verified.Select(e => e.Row).ToArray()), ("bodies", verified.Select(e => e.Body).ToArray()));
}
