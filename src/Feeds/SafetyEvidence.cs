using System.Globalization;
using System.Text.Json;
using Highland.Domain;

namespace Highland.Feeds;

public static class SafetyEvidence
{
    // A rejected row or an interrupted chain can still contain an independently valid stop signal.
    public static IEnumerable<Evidence> Extract(Snapshot batch, IEnumerable<Evidence> uncommitted)
    {
        foreach (var row in uncommitted)
        {
            var member = JsonSerializer.Deserialize<MemberFact>(row.Body)!;
            foreach (var signal in Signals(member.MemberId, member.Snapshot, member.EffectiveAt, member.Consent,
                member.Enrollment == Enrollment.Deceased, member.LastContact?.Outcome, member.LastContact?.At,
                member.Phone, row.Page, row.Row))
                yield return signal;
        }

        foreach (var issue in batch.Rejections.Where(r => r.Feed == HighlandExport.Members && r.Payload.Length > 0))
        {
            if (issue.Reason == "invalid_json")
                continue;
            using var payload = JsonDocument.Parse(issue.Payload);
            var root = payload.RootElement;
            if (issue.Row > 0)
            {
                foreach (var signal in FromRow(root, batch.Date, issue.Page, issue.Row))
                    yield return signal;
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var rows)
                && rows.ValueKind == JsonValueKind.Array)
            {
                // Never borrow another page's date. An undated stop sorts before dated facts
                // so a permissive winner still requires explicit safety confirmation.
                DateOnly date = default;
                if (root.TryGetProperty("snapshot_date", out var value) && value.ValueKind == JsonValueKind.String)
                    DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out date);
                var position = 0;
                foreach (var row in rows.EnumerateArray())
                    foreach (var signal in FromRow(row, date, issue.Page, ++position))
                        yield return signal;
            }
        }
    }

    private static IEnumerable<Evidence> FromRow(JsonElement row, DateOnly date, int page, int position)
    {
        if (HighlandExport.MemberId(row) is not { } id)
            return [];
        string? Value(string name) => row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()?.Trim() : null;
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var outcome = HighlandExport.Outcome(Value("last_contact_outcome"));
        var time = Canonical.Instant(Value("last_contact_at"));
        Consent? consent = Value("outreach_consent")?.ToLowerInvariant() switch
        {
            "revoked" => Consent.Revoked,
            "unknown" => Consent.Unknown,
            _ => null
        };
        var deceased = string.Equals(Value("enrollment_status"), "deceased", StringComparison.OrdinalIgnoreCase);
        return Signals(id, date, at, consent, deceased, outcome, time, HighlandExport.Phone(row), page, position);
    }

    private static IEnumerable<Evidence> Signals(string id, DateOnly snapshot, DateTimeOffset at, Consent? consent,
        bool deceased, Disposition? outcome, DateTimeOffset? time, string? phone, int page, int row)
    {
        if (phone is not null)
        {
            // A failed import can disprove the old number, never authorize the replacement.
            var change = new PhoneStop(id, Canonical.Phone(phone), snapshot == default ? null : at, UnverifiedChange: true);
            yield return new("channel", page, row, id, Canonical.Fingerprint(change), JsonSerializer.Serialize(change));
        }
        if (outcome == Disposition.WrongNumber)
        {
            // This phone is evidence for channel suppression, not an identity or contact-field update.
            var block = new PhoneStop(id, Canonical.Phone(phone), time);
            yield return new("channel", page, row, id, Canonical.Fingerprint(block), JsonSerializer.Serialize(block));
        }
        if (consent == Consent.Granted) consent = null;
        if (outcome == Disposition.OptOut && time is null) consent = Consent.Revoked;
        deceased |= outcome == Disposition.ReportedDeceased && time is null;
        var contact = time.HasValue && outcome is Disposition.OptOut or Disposition.ReportedDeceased
            ? new Contact(time.Value, outcome.Value) : null;
        if (consent is null && !deceased && contact is null)
            yield break;
        var signal = new MemberFact(id, snapshot, at, null, null, null, null, null, null, null, null, [],
            contact, consent, deceased ? Enrollment.Deceased : null);
        yield return new("safety", page, row, id, Canonical.Fingerprint(signal), JsonSerializer.Serialize(signal));
    }
}
