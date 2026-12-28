using System.Text.Json.Serialization;

namespace Highland.Domain;

public sealed record OutcomeFact(string MemberId, Contact Contact, string? Phone);

public sealed record MemberState(
    string MemberId,
    string[] Aliases,
    string? FirstName,
    string? LastName,
    string? Sex,
    int? BirthYear,
    string? Phone,
    string? PreferredLanguage,
    string? CareManager,
    int? RiskTier,
    Consent? Consent,
    Enrollment? Enrollment,
    Contact? LastContact,
    bool WrongNumber,
    GapResult Gaps,
    string[] Holds,
    string[] ReviewReasons,
    string[] PossibleMatches,
    string? SafetyBasis,
    Dictionary<string, string> Sources)
{
    [JsonIgnore] public int Score => Gaps.Open.Length;
    [JsonIgnore] public bool Listed => Score > 0 && Holds.Length == 0
        && Consent != Domain.Consent.Revoked && Enrollment != Domain.Enrollment.Deceased;
    [JsonIgnore] public bool LanguageSupport => PreferredLanguage?.Split('-')[0] != "en";

    public string? PhoneBlock(DateTimeOffset now, Policy policy)
    {
        if (Consent == Domain.Consent.Revoked) return "revoked";
        if (Enrollment == Domain.Enrollment.Deceased) return "deceased";
        if (Holds.Length > 0) return "safety_hold";
        if (Score == 0) return "no_open_gaps";
        if (Consent != Domain.Consent.Granted) return "consent_review";
        if (Enrollment is null) return "enrollment_review";
        if (WrongNumber) return "wrong_number";
        if (Canonical.Phone(Phone) is null) return "unusable_phone";
        if (policy.Cooldown > TimeSpan.Zero && LastContact?.At > now - policy.Cooldown) return "cooldown";
        return null;
    }
}
