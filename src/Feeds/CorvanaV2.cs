using System.Text.Json;
using Highland.Domain;
using static Highland.Feeds.HighlandExport;

namespace Highland.Feeds;

public static class CorvanaV2
{
    public static MemberFact Member(JsonElement row)
    {
        var id = MemberId(row, "member_id") ?? throw new InvalidFeed("invalid_member_id");
        var updated = SourceTime(row) ?? throw new InvalidFeed("invalid_source_time");
        var consent = NestedText(row, "consent", "outreach") switch
        {
            "GRANTED" => Consent.Granted,
            "DENIED" => Consent.Revoked,
            "UNSPECIFIED" => Consent.Unknown,
            _ => throw new InvalidFeed("invalid_consent")
        };
        var status = Text(row, "status") switch
        {
            "ACTIVE" => Enrollment.Active,
            "DECEASED" => Enrollment.Deceased,
            "DISENROLLED" => Enrollment.Disenrolled,
            _ => throw new InvalidFeed("invalid_enrollment")
        };

        var timestamp = NestedText(row, "last_contact", "ts");
        if (timestamp is not null && Utc(timestamp) is null)
            throw new InvalidFeed("invalid_contact_time");
        var contact = ReadContact(timestamp, NestedText(row, "last_contact", "outcome"));
        var language = Text(row, "lang");
        if (language is not null && language.Length != 2)
            throw new InvalidFeed("invalid_language");
        var (open, closed) = Measures(row);
        var profile = Profile(row, id, updated, NestedText(row, "name", "given"), NestedText(row, "name", "family"),
            language, Object(row, "risk"), "tier", open, contact, consent, status);
        return closed.Length == 0 ? profile : profile with { ClosedGaps = closed };
    }

    internal static DateTimeOffset? Utc(string? text) => text?.EndsWith('Z') == true ? Canonical.Instant(text) : null;

    internal static DateTimeOffset? SourceTime(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("source_updated_at", out var time)
            && time.ValueKind == JsonValueKind.String ? Utc(time.GetString()) : null;

    private static JsonElement? Object(JsonElement row, string key)
    {
        if (!row.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.Object ? value : throw new InvalidFeed("invalid_object");
    }

    private static string? NestedText(JsonElement row, string section, string field) =>
        Object(row, section) is { } value ? Text(value, field) : null;

    private static (string[] Open, string[] Closed) Measures(JsonElement row)
    {
        if (!row.TryGetProperty("gaps", out var gaps) || gaps.ValueKind == JsonValueKind.Null)
            return ([], []);
        if (gaps.ValueKind != JsonValueKind.Array || gaps.GetArrayLength() > 100)
            throw new InvalidFeed("invalid_gaps");
        var open = new SortedSet<string>(StringComparer.Ordinal);
        var closed = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var gap in gaps.EnumerateArray())
        {
            if (gap.ValueKind != JsonValueKind.Object || Canonical.Id(Text(gap, "measure")) is not { } code)
                throw new InvalidFeed("invalid_gap_code");
            var target = Text(gap, "status") switch
            {
                "open" => open, "closed" => closed, _ => throw new InvalidFeed("invalid_gap_status")
            };
            target.Add(code);
        }
        if (open.Overlaps(closed))
            throw new InvalidFeed("conflicting_gap_status");
        return ([.. open], [.. closed]);
    }
}
