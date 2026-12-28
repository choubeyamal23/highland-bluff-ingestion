using System.Text.Json;
using Highland.Domain;

namespace Highland.Feeds;

public static class SafetyEvidence
{
    // A rejected row or an interrupted chain can still contain an independently valid stop signal.
    public static IEnumerable<Evidence> Extract(Snapshot batch, bool interrupted)
    {
        if (interrupted)
        {
            foreach (var row in batch.Facts.Where(f => f.Feed == HighlandExport.Members))
            {
                var member = JsonSerializer.Deserialize<MemberFact>(row.Body)!;
                var signal = Signal(member.MemberId, member.Snapshot, member.EffectiveAt, member.Consent == Consent.Revoked,
                    member.Enrollment == Enrollment.Deceased, member.LastContact, row.Page, row.Row);
                if (signal is not null)
                    yield return signal;
            }
        }

        foreach (var issue in batch.Rejections.Where(r => r.Feed == HighlandExport.Members && r.Payload.Length > 0))
        {
            if (issue.Reason == "invalid_json")
                continue;
            using var payload = JsonDocument.Parse(issue.Payload);
            var root = payload.RootElement;
            if (issue.Row > 0)
            {
                if (FromRow(root, batch.Date, issue.Page, issue.Row) is { } signal)
                    yield return signal;
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var rows)
                && rows.ValueKind == JsonValueKind.Array)
            {
                var position = 0;
                foreach (var row in rows.EnumerateArray())
                    if (FromRow(row, batch.Date, issue.Page, ++position) is { } signal)
                        yield return signal;
            }
        }
    }

    private static Evidence? FromRow(JsonElement row, DateOnly date, int page, int position)
    {
        if (HighlandExport.MemberId(row) is not { } id)
            return null;
        string? Value(string name) => row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()?.Trim() : null;
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var outcome = HighlandExport.Outcome(Value("last_contact_outcome"));
        var time = Canonical.Instant(Value("last_contact_at"));
        var revoked = string.Equals(Value("outreach_consent"), "revoked", StringComparison.OrdinalIgnoreCase);
        var deceased = string.Equals(Value("enrollment_status"), "deceased", StringComparison.OrdinalIgnoreCase);
        return Signal(id, date, at, revoked || outcome == Disposition.OptOut && time is null,
            deceased || outcome == Disposition.ReportedDeceased && time is null,
            outcome.HasValue && time.HasValue ? new Contact(time.Value, outcome.Value) : null, page, position);
    }

    private static Evidence? Signal(string id, DateOnly snapshot, DateTimeOffset at, bool revoked, bool deceased,
        Contact? contact, int page, int row)
    {
        if (contact?.Outcome is not (Disposition.OptOut or Disposition.ReportedDeceased))
            contact = null;
        if (!revoked && !deceased && contact is null)
            return null;
        var signal = new MemberFact(id, snapshot, at, null, null, null, null, null, null, null, null, [],
            contact, revoked ? Consent.Revoked : null, deceased ? Enrollment.Deceased : null);
        return new("safety", page, row, id, Canonical.Fingerprint(signal), JsonSerializer.Serialize(signal));
    }
}
