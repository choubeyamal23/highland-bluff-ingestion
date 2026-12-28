using System.Globalization;
using System.Text.Json;
using Highland.Domain;

namespace Highland.Feeds;

public sealed class SafetyEvidence(Policy policy)
{
    // A rejected row or an interrupted chain can still contain an independently valid stop signal.
    public IEnumerable<Evidence> Extract(Snapshot batch, IEnumerable<Evidence> uncommitted)
    {
        foreach (var row in uncommitted)
        {
            var member = JsonSerializer.Deserialize<MemberFact>(row.Body)!;
            foreach (var signal in Signals(member.MemberId, member.Snapshot, member.EffectiveAt, member.Consent,
                member.Enrollment, member.LastContact?.Outcome, member.LastContact?.At,
                member.Phone, row.Page, row.Row, member.FirstName, member.LastName, member.BirthYear))
                yield return signal with { SchemaVersion = row.SchemaVersion };
        }

        foreach (var issue in batch.Rejections.Where(r => r.Feed is HighlandExport.Members or HighlandExport.MembersV2
            && r.Payload.Length > 0))
        {
            if (issue.Reason == "invalid_json")
                continue;
            var v2 = issue.Feed == HighlandExport.MembersV2;
            using var payload = JsonDocument.Parse(issue.Payload);
            var root = payload.RootElement;
            if (issue.Row > 0)
            {
                foreach (var signal in FromRow(root, batch.Date, issue.Page, issue.Row, v2))
                    yield return signal with { SchemaVersion = v2 ? 2 : 1 };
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
                    foreach (var signal in FromRow(row, date, issue.Page, ++position, v2))
                        yield return signal with { SchemaVersion = v2 ? 2 : 1 };
            }
        }
    }

    private IEnumerable<Evidence> FromRow(JsonElement row, DateOnly date, int page, int position, bool v2)
    {
        if (HighlandExport.MemberId(row, v2 ? "member_id" : "mbr_id") is not { } id)
            return [];
        string? Value(string name, string? nested = null)
        {
            if (!row.TryGetProperty(name, out var v))
                return null;
            if (nested is not null && (v.ValueKind != JsonValueKind.Object || !v.TryGetProperty(nested, out v)))
                return null;
            return v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
        }
        var at = v2 ? CorvanaV2.SourceTime(row) ?? DateTimeOffset.MinValue
            : new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        date = DateOnly.FromDateTime(at.UtcDateTime);
        var outcome = HighlandExport.Outcome(v2 ? Value("last_contact", "outcome") : Value("last_contact_outcome"));
        var time = v2 ? CorvanaV2.Utc(Value("last_contact", "ts")) : Canonical.Instant(Value("last_contact_at"));
        Consent? consent = (v2 ? Value("consent", "outreach") : Value("outreach_consent"))?.ToLowerInvariant() switch
        {
            "revoked" or "denied" => Consent.Revoked,
            "unknown" or "unspecified" => Consent.Unknown,
            _ => null
        };
        Enrollment? enrollment = Value(v2 ? "status" : "enrollment_status")?.ToLowerInvariant() switch
        {
            "deceased" => Enrollment.Deceased,
            "disenrolled" => Enrollment.Disenrolled,
            _ => null
        };
        int? year = row.TryGetProperty("birth_year", out var y) && y.ValueKind == JsonValueKind.Number
            && y.TryGetInt32(out var n) && n > 0 && (date == default || n >= date.Year - 125 && n <= date.Year) ? n : null;
        return Signals(id, date, at, consent, enrollment, outcome, time, HighlandExport.Phone(row), page, position,
            Canonical.Text(v2 ? Value("name", "given") : Value("first_name")),
            Canonical.Text(v2 ? Value("name", "family") : Value("last_name")), year);
    }

    private IEnumerable<Evidence> Signals(string id, DateOnly snapshot, DateTimeOffset at, Consent? consent,
        Enrollment? enrollment, Disposition? outcome, DateTimeOffset? time, string? phone, int page, int row,
        string? first, string? last, int? year)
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
        if (enrollment is not (Enrollment.Deceased or Enrollment.Disenrolled)) enrollment = null;
        if (outcome == Disposition.ReportedDeceased && time is null) enrollment = Enrollment.Deceased;
        var contact = time.HasValue && outcome is Disposition.OptOut or Disposition.ReportedDeceased
            ? new Contact(time.Value, outcome.Value) : null;
        if (consent is null && enrollment is null && contact is null)
            yield break;
        // Corroboration can hold a candidate, but must never publish withheld demographics or link it.
        var stopKey = consent == Consent.Revoked || enrollment is not null || contact is not null
            ? Identity.ComparisonKey(policy, first, last, year, phone) : null;
        var signal = new MemberFact(id, snapshot, at, null, null, null, null, null, null, null, null, [],
            contact, consent, enrollment, StopMatchKey: stopKey);
        yield return new("safety", page, row, id, Canonical.Fingerprint(signal), JsonSerializer.Serialize(signal));
    }
}
