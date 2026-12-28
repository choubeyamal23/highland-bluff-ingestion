namespace Highland.Domain;

public sealed class MemberMerge
{
    public const string ManagerConflict = "base_routing_conflict";
    private sealed record Event(MemberFact Fact, string Hash);
    private sealed record Signal<T>(T Value, DateTimeOffset At, string Hash) where T : struct;
    private sealed record ContactEvent(Contact Contact, string? Phone, string Hash);

    private readonly Event[] events;
    private readonly Dictionary<string, string> sources = new(StringComparer.Ordinal);

    public MemberMerge(IEnumerable<MemberFact> facts)
    {
        events = facts.Select(f => new Event(f, Canonical.Fingerprint(f))).DistinctBy(e => e.Hash)
            .OrderByDescending(e => e.Fact.EffectiveAt).ThenBy(e => e.Hash, StringComparer.Ordinal).ToArray();
        if (events.Length == 0)
            throw new ArgumentException("missing_member_facts");
    }

    public string? Identity(Policy policy) =>
        Domain.Identity.ComparisonKey(policy, FirstName, LastName, Field("birth_year", f => f.BirthYear), Phone());

    public string? Sex => Field("sex", f => f.Sex);
    public string? FirstName => Field("first_name", f => f.FirstName);
    public string? LastName => Field("last_name", f => f.LastName);

    private string? Phone()
    {
        var winner = events.Where(e => e.Fact.Phone is not null)
            .OrderByDescending(e => e.Fact.EffectiveAt)
            .ThenByDescending(e => Canonical.Phone(e.Fact.Phone) is null).FirstOrDefault();
        if (winner is null)
            return null;
        sources["phone"] = winner.Hash;
        return winner.Fact.Phone;
    }

    private T? Field<T>(string name, Func<MemberFact, T?> read)
    {
        foreach (var e in events)
        {
            if (read(e.Fact) is not { } value)
                continue;
            sources[name] = e.Hash;
            return value;
        }
        return default;
    }

    private string? BaseManager(ISet<string> reviews)
    {
        var latest = events.FirstOrDefault(e => e.Fact.CareManager is not null);
        if (latest is null)
            return null;
        if (events.Any(e => e.Fact.EffectiveAt == latest.Fact.EffectiveAt && e.Fact.CareManager is { } manager
            && !string.Equals(manager, latest.Fact.CareManager, StringComparison.OrdinalIgnoreCase)))
        {
            reviews.Add(ManagerConflict);
            return null;
        }
        sources["care_manager"] = latest.Hash;
        return latest.Fact.CareManager;
    }

    private T? SafetyField<T>(string name, Signal<T>[] signals, T stop, Func<T, int> severity) where T : struct
    {
        // Opt-outs and death persist across both versions, including older events arriving late.
        var winner = signals.OrderByDescending(s => s.Value.Equals(stop))
            .ThenByDescending(s => s.At).ThenByDescending(s => severity(s.Value))
            .ThenBy(s => s.Hash, StringComparer.Ordinal).FirstOrDefault();
        if (winner is null)
            return null;
        sources[name] = winner.Hash;
        return winner.Value;
    }

    public MemberState Resolve(Policy policy, IEnumerable<ClaimFact> claims, IEnumerable<OutcomeFact> outcomes,
        string[] possibleMatches, IEnumerable<string> externalHolds, IReadOnlySet<string> approvals,
        string[] separationEvidence, PhoneStop[]? phoneStops = null)
    {
        sources.Clear();
        var facts = events.Select(e => e.Fact).ToArray();
        var aliases = facts.Select(f => f.MemberId).Distinct().Order(StringComparer.Ordinal).ToArray();
        var gaps = GapReconciliation.Evaluate(policy, facts, claims);
        phoneStops ??= [];
        var contacts = events.Where(e => e.Fact.LastContact is not null)
            .Select(e => new ContactEvent(e.Fact.LastContact!, e.Fact.Phone, e.Hash))
            .Concat(outcomes.Select(o => new ContactEvent(o.Contact, o.Phone, Canonical.Fingerprint(o))))
            .Concat(phoneStops.Where(s => !s.UnverifiedChange && s.At.HasValue).Select(s =>
                new ContactEvent(new(s.At!.Value, Disposition.WrongNumber), s.Phone, Canonical.Fingerprint(s))))
            .OrderByDescending(e => e.Contact.At).ThenByDescending(e => e.Contact.Outcome == Disposition.WrongNumber)
            .ThenBy(e => e.Hash, StringComparer.Ordinal).ToArray();
        var last = contacts.FirstOrDefault();
        if (last is not null)
            sources["last_contact"] = last.Hash;
        var phone = Phone();
        var verifiedAt = events.FirstOrDefault(e => e.Hash == sources.GetValueOrDefault("phone"))?.Fact.EffectiveAt;
        var unverified = phoneStops.Any(s => s.UnverifiedChange && (s.At is null || verifiedAt is null || s.At >= verifiedAt)
            && s.Phone != Canonical.Phone(phone));
        if (unverified)
            phone = string.Empty;
        bool AffectsPhone(string? observed) => Canonical.Phone(observed) is not { } key || key == Canonical.Phone(phone);
        var wrongNumber = contacts.Any(c => c.Contact.Outcome == Disposition.WrongNumber && AffectsPhone(c.Phone))
            || phoneStops.Any(s => !s.UnverifiedChange && !s.At.HasValue && AffectsPhone(s.Phone));

        var consents = events.Where(e => e.Fact.Consent.HasValue)
            .Select(e => new Signal<Consent>(e.Fact.Consent!.Value, e.Fact.EffectiveAt, e.Hash))
            .Concat(contacts.Where(c => c.Contact.Outcome == Disposition.OptOut)
                .Select(c => new Signal<Consent>(Consent.Revoked, c.Contact.At, c.Hash))).ToArray();
        var enrollments = events.Where(e => e.Fact.Enrollment.HasValue)
            .Select(e => new Signal<Enrollment>(e.Fact.Enrollment!.Value, e.Fact.EffectiveAt, e.Hash))
            .Concat(contacts.Where(c => c.Contact.Outcome == Disposition.ReportedDeceased)
                .Select(c => new Signal<Enrollment>(Enrollment.Deceased, c.Contact.At, c.Hash))).ToArray();
        var consent = SafetyField("consent", consents, Consent.Revoked, c => c == Consent.Unknown ? 1 : 0);
        var enrollment = SafetyField("enrollment", enrollments, Enrollment.Deceased, e => e switch
            { Enrollment.Disenrolled => 2, Enrollment.Pending => 1, _ => 0 });

        var holds = new SortedSet<string>(externalHolds, StringComparer.Ordinal);
        var reviews = new SortedSet<string>(StringComparer.Ordinal);
        if (consent == Consent.Revoked && consents.Any(s => s.Value != Consent.Revoked))
            holds.Add("consent_conflict");
        if (enrollment == Enrollment.Deceased && enrollments.Any(s => s.Value != Enrollment.Deceased))
            holds.Add("death_conflict");
        if (facts.Select(f => f.BirthYear).OfType<int>().Distinct().Skip(1).Any()
            || facts.Select(f => f.Sex).OfType<string>().Distinct().Skip(1).Any())
            reviews.Add("demographic_conflict");
        if (possibleMatches.Length > 0) holds.Add("ambiguous_identity");
        if (gaps.ClaimConflict) holds.Add("claim_conflict");
        if (gaps.UnmappedGap) reviews.Add("unmapped_gap");
        if (events.FirstOrDefault(e => e.Fact.InvalidRiskTier || e.Fact.RiskTier.HasValue)?.Fact.InvalidRiskTier == true)
            reviews.Add("invalid_risk_tier");
        if (consent is null or Consent.Unknown) reviews.Add("consent_review");
        if (enrollment is null) reviews.Add("enrollment_review");
        if (wrongNumber) reviews.Add("wrong_number");
        if (unverified) reviews.Add("unverified_phone");
        if (Canonical.Phone(phone) is null) reviews.Add("unusable_phone");
        if (events.Any(e => e.Fact.LastContact is { } c
            && DateOnly.FromDateTime(c.At.UtcDateTime) > e.Fact.Snapshot))
            reviews.Add("contact_after_snapshot");

        // Confirmation can address separation or re-enrollment, never opt-out or death.
        string? basis = null;
        if (separationEvidence.Length > 0
            || enrollment is Enrollment.Active or Enrollment.Pending && enrollments.Any(s => s.Value == Enrollment.Disenrolled))
        {
            basis = Canonical.Fingerprint(new { aliases, consents, enrollments, separationEvidence });
            if (!approvals.Contains(basis))
                holds.Add("safety_confirmation");
        }
        // Preserve the serialized provenance order for unchanged records across upgrades.
        return new(aliases[0], aliases, FirstName, LastName,
            Sex, Field("birth_year", f => f.BirthYear), phone, Field("preferred_language", f => f.PreferredLanguage),
            BaseManager(reviews), Field("risk_tier", f => f.RiskTier), consent, enrollment,
            last?.Contact, wrongNumber, gaps, [.. holds], [.. reviews], possibleMatches, basis, new(sources));
    }
}
