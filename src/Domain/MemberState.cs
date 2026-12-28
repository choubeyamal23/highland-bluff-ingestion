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
    [JsonIgnore] public MemberCard Card => new(MemberId, FirstName, LastName, PreferredLanguage, Consent, Enrollment,
        LastContact, WrongNumber, Canonical.Phone(Phone) is not null, Gaps.Open, Holds, ReviewReasons);
    [JsonIgnore] public int Score => Card.Score;
    [JsonIgnore] public bool Listed => Card.Listed;
    [JsonIgnore] public bool LanguageSupport => Card.LanguageSupport;
    public string? PhoneBlock(DateTimeOffset now, Policy policy) => Card.PhoneBlock(now, policy);
}

// The ranked read model deliberately excludes phone numbers, demographics and evidence history.
public sealed record MemberCard(string MemberId, string? FirstName, string? LastName, string? PreferredLanguage,
    Consent? Consent, Enrollment? Enrollment, Contact? LastContact, bool WrongNumber, bool ValidPhone,
    string[] OpenGaps, string[] Holds, string[] ReviewReasons)
{
    [JsonIgnore] public int Score => OpenGaps.Length;
    [JsonIgnore] public bool Listed => Score > 0 && Holds.Length == 0
        && Consent != Domain.Consent.Revoked && Enrollment is not (Domain.Enrollment.Deceased or Domain.Enrollment.Disenrolled);
    [JsonIgnore] public bool LanguageSupport => PreferredLanguage?.Split('-')[0] != "en";

    public string? PhoneBlock(DateTimeOffset now, Policy policy)
    {
        if (Consent == Domain.Consent.Revoked) return "revoked";
        if (Enrollment == Domain.Enrollment.Deceased) return "deceased";
        if (Enrollment == Domain.Enrollment.Disenrolled) return "disenrolled";
        if (Holds.Length > 0) return "safety_hold";
        if (Score == 0) return "no_open_gaps";
        if (Consent != Domain.Consent.Granted) return "consent_review";
        if (Enrollment is null) return "enrollment_review";
        if (WrongNumber) return "wrong_number";
        if (!ValidPhone) return "unusable_phone";
        if (policy.Cooldown > TimeSpan.Zero && LastContact?.At > now - policy.Cooldown) return "cooldown";
        return null;
    }
}
