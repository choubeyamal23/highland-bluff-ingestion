using System.Globalization;
using System.Text.Json;
using Highland.Domain;

namespace Highland.Feeds;

public sealed class InvalidFeed(string reason) : Exception(reason);

public static class HighlandExport
{
    public const string Members = "members";
    public const string MembersV2 = "members_v2";
    public const string Claims = "claims";
    public const string Metadata = "metadata";
    public const int PageSize = 50;

    public static void CheckDictionary(JsonElement root)
    {
        string[] required = ["mbr_id", "risk_tier", "open_gaps", "last_contact_at", "outreach_consent", "enrollment_status"];
        if (root.ValueKind != JsonValueKind.Object || Text(root, "api_version") != "v1"
            || !root.TryGetProperty("pagination", out var pages) || pages.ValueKind != JsonValueKind.Object
            || Text(pages, "style") != "page" || Number(pages, "page_size") != PageSize
            || !root.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object
            || required.Any(field => Text(fields, field, 1024) is null))
            throw new InvalidFeed("metadata_contract_changed");
    }

    public static MemberFact Member(JsonElement row, DateOnly snapshot)
    {
        var id = MemberId(row) ?? throw new InvalidFeed("invalid_member_id");
        Consent? consent = Text(row, "outreach_consent")?.ToLowerInvariant() switch
        {
            "unknown" => Consent.Unknown, "granted" => Consent.Granted, "revoked" => Consent.Revoked,
            null => null, _ => throw new InvalidFeed("invalid_consent")
        };
        Enrollment? enrollment = Text(row, "enrollment_status")?.ToLowerInvariant() switch
        {
            "active" => Enrollment.Active, "pending" => Enrollment.Pending, "deceased" => Enrollment.Deceased,
            null => null, _ => throw new InvalidFeed("invalid_enrollment")
        };
        // This export has no general update instant. Contact time dates only the outcome.
        var effective = new DateTimeOffset(snapshot.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        return Profile(row, id, effective, Text(row, "first_name"), Text(row, "last_name"),
            Text(row, "preferred_language"), row, "risk_tier", Gaps(row),
            ReadContact(Text(row, "last_contact_at"), Text(row, "last_contact_outcome")), consent, enrollment);
    }

    internal static MemberFact Profile(JsonElement row, string id, DateTimeOffset effective, string? first,
        string? last, string? language, JsonElement? riskContainer, string riskField, string[] gaps,
        Contact? contact, Consent? consent, Enrollment? enrollment)
    {
        var snapshot = DateOnly.FromDateTime(effective.UtcDateTime);
        var year = Number(row, "birth_year");
        if (year < snapshot.Year - 125 || year > snapshot.Year)
            throw new InvalidFeed("invalid_birth_year");
        int? tier = null;
        var invalidTier = false;
        if (riskContainer is { } container && container.TryGetProperty(riskField, out var risk)
            && risk.ValueKind != JsonValueKind.Null)
        {
            if (risk.ValueKind == JsonValueKind.Number && risk.TryGetInt32(out var number))
                tier = number;
            else
                invalidTier = true;
        }
        if (language is not null)
            language = Canonical.Language(language) ?? throw new InvalidFeed("invalid_language");
        var sex = Text(row, "sex")?.ToUpperInvariant();
        if (sex is not (null or "M" or "F" or "X" or "U"))
            throw new InvalidFeed("invalid_sex");
        return new(id, snapshot, effective, first, last, sex,
            year, Phone(row), language, Text(row, "care_manager"), tier,
            gaps, contact, consent, enrollment, invalidTier);
    }

    internal static Contact? ReadContact(string? time, string? outcome)
    {
        if (time is null && outcome is null)
            return null;
        return new(Canonical.Instant(time) ?? throw new InvalidFeed("invalid_contact_time"),
            Outcome(outcome) ?? throw new InvalidFeed("invalid_contact_outcome"));
    }

    public static Disposition? Outcome(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "reached" => Disposition.Reached,
        "no_answer" => Disposition.NoAnswer,
        "voicemail" or "left_voicemail" => Disposition.Voicemail,
        "wrong_number" => Disposition.WrongNumber,
        "opt_out" => Disposition.OptOut,
        "reported_deceased" => Disposition.ReportedDeceased,
        _ => null
    };

    public static ClaimFact Claim(JsonElement row)
    {
        var id = MemberId(row) ?? throw new InvalidFeed("invalid_member_id");
        var code = Canonical.Id(Text(row, "code")) ?? throw new InvalidFeed("invalid_code");
        var service = Date(row, "service_date");
        var received = Date(row, "received_date");
        if (received < service)
            throw new InvalidFeed("invalid_claim_chronology");
        var claimId = OptionalId(row, "claim_id");
        var reversed = OptionalId(row, "reverses_claim_id");
        if (reversed is not null && (claimId is null || reversed == claimId))
            throw new InvalidFeed("invalid_reversal");
        return new(id, code, service, received, claimId, reversed);
    }

    public static string? MemberId(JsonElement row, string key = "mbr_id") =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var id)
            && id.ValueKind == JsonValueKind.String ? Canonical.Id(id.GetString()) : null;

    private static string? OptionalId(JsonElement row, string name) =>
        Text(row, name) is { } text ? Canonical.Id(text) ?? throw new InvalidFeed("invalid_claim_id") : null;

    internal static string? Phone(JsonElement row)
    {
        if (!row.TryGetProperty("phone", out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        // Null means no update. An explicit unusable value supersedes a previously usable number.
        var text = value.ValueKind == JsonValueKind.String ? Canonical.Text(value.GetString(), 64) : null;
        return Canonical.Phone(text) ?? string.Empty;
    }

    private static string[] Gaps(JsonElement row)
    {
        if (!row.TryGetProperty("open_gaps", out var gaps) || gaps.ValueKind == JsonValueKind.Null)
            return [];
        if (gaps.ValueKind != JsonValueKind.Array || gaps.GetArrayLength() > 100)
            throw new InvalidFeed("invalid_gaps");
        var values = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in gaps.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || Canonical.Id(item.GetString()) is not { } code)
                throw new InvalidFeed("invalid_gap_code");
            values.Add(code);
        }
        return [.. values];
    }

    public static string? Text(JsonElement row, string name, int limit = 100)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String || Canonical.Text(value.GetString(), limit) is not { } text)
            throw new InvalidFeed("invalid_text");
        return text;
    }

    public static int? Number(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            throw new InvalidFeed("invalid_number");
        return number;
    }

    public static DateOnly Date(JsonElement row, string name) =>
        DateOnly.TryParseExact(Text(row, name), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : throw new InvalidFeed("invalid_date");
}
