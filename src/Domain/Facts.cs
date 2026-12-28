using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Highland.Domain;

public enum Consent { Unknown, Granted, Revoked }
public enum Enrollment { Active, Pending, Deceased, Disenrolled }
public enum Disposition { NoAnswer, Reached, Voicemail, WrongNumber, OptOut, ReportedDeceased }

public sealed record Contact(DateTimeOffset At, Disposition Outcome);
public sealed record PhoneStop(string MemberId, string? Phone, DateTimeOffset? At, bool UnverifiedChange = false);

public sealed record MemberFact(
    string MemberId,
    DateOnly Snapshot,
    DateTimeOffset EffectiveAt,
    string? FirstName,
    string? LastName,
    string? Sex,
    int? BirthYear,
    string? Phone,
    string? PreferredLanguage,
    string? CareManager,
    int? RiskTier,
    string[] Gaps,
    Contact? LastContact,
    Consent? Consent,
    Enrollment? Enrollment,
    bool InvalidRiskTier = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StopMatchKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ClosedGaps = null);

public sealed record ClaimFact(
    string MemberId,
    string Code,
    DateOnly ServiceDate,
    DateOnly ReceivedDate,
    string? ClaimId = null,
    string? ReversesClaimId = null);

public static class Canonical
{
    public static string Fingerprint<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static string? Id(string? value)
    {
        var id = value?.Trim();
        return id is { Length: > 0 and <= 100 }
            && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':')
            ? id.ToUpperInvariant() : null;
    }

    public static string? Text(string? value, int maxLength = 100)
    {
        if (value is null || value.Length > maxLength || value.Any(char.IsControl))
            return null;
        var text = value.Trim().Normalize(NormalizationForm.FormC);
        return text.Length > 0 ? text : null;
    }

    public static string? Language(string? value)
    {
        var code = Text(value, 16)?.ToLowerInvariant();
        if (code is null)
            return null;
        var parts = code.Split('-');
        return parts[0].Length is 2 or 3 && parts[0].All(char.IsAsciiLetter)
            && parts.Skip(1).All(p => p.Length is >= 2 and <= 8 && p.All(char.IsAsciiLetterOrDigit))
            ? code : null;
    }

    public static string? Phone(string? value)
    {
        if (value is null || value.Any(c => !char.IsAsciiDigit(c) && c is not (' ' or '(' or ')' or '-' or '.' or '+')))
            return null;
        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (value.Contains('+') && (digits.Length != 11 || !value.StartsWith("+1", StringComparison.Ordinal)
            || value.LastIndexOf('+') != 0))
            return null;
        if (digits is { Length: 11 } && digits[0] == '1')
            digits = digits[1..];
        return digits.Length == 10 && digits.Distinct().Count() > 1 ? digits : null;
    }

    public static DateTimeOffset? Instant(string? text)
    {
        if (text is null || !(text.EndsWith('Z') || text.Length > 6 && text[^6] is '+' or '-' && text[^3] == ':'))
            return null;
        return DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
            CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var time) ? time : null;
    }
}
