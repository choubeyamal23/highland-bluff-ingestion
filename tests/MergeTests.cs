using Highland.Domain;

namespace Highland.Tests;

public sealed class MergeTests
{
    internal static readonly Policy Rules = new(new(2026, new()
    {
        ["CBP"] = ["CBP"], ["GSD"] = ["GSD"]
    }, 0, ["Example Ex"]));
    internal static readonly DateOnly Day = new(2026, 1, 10);
    internal static readonly DateTimeOffset At = new(2026, 1, 10, 0, 0, 0, TimeSpan.Zero);
    internal static readonly MemberFact Original = new("TEST-A", Day, At, "Example", "Test", "X", 1980,
        "2025550100", "en", "team-a", 4, ["CBP", "GSD"], null, Consent.Granted, Enrollment.Active);
    internal static readonly ClaimFact Claim = new("TEST-A", "CBP", Day, Day, "E1");

    private static MemberState Merge(MemberFact[] facts, ClaimFact[]? claims = null, OutcomeFact[]? outcomes = null) =>
        new MemberMerge(facts).Resolve(Rules, claims ?? [], outcomes ?? [], [], [], new HashSet<string>(), []);

    [Fact]
    public void Later_explicit_fields_win_in_either_arrival_order_but_outreach_has_its_own_clock()
    {
        var earlier = Original with { LastContact = new(At.AddDays(3), Disposition.Voicemail) };
        var later = Original with
        {
            EffectiveAt = At.AddDays(1), CareManager = null, PreferredLanguage = "vi", Gaps = [],
            LastContact = new(At, Disposition.NoAnswer)
        };
        var result = Merge([later, earlier]);
        Assert.Equal(Canonical.Fingerprint(result), Canonical.Fingerprint(Merge([earlier, later, earlier])));
        Assert.Equal("vi", result.PreferredLanguage);
        Assert.True(result.LanguageSupport);
        Assert.Equal("team-a", result.CareManager);
        Assert.Equal(earlier.LastContact, result.LastContact);
        Assert.Equal(2, result.Score);
        Assert.Contains("contact_after_snapshot", result.ReviewReasons);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Opt_out_and_death_win_even_against_a_later_permissive_event(bool revoked)
    {
        var unsafeFact = revoked ? Original with { Consent = Consent.Revoked }
            : Original with { Enrollment = Enrollment.Deceased };
        var tie = Merge([unsafeFact, Original]);
        Assert.False(tie.Listed);
        Assert.NotNull(tie.PhoneBlock(At, Rules));
        Assert.Equal(Canonical.Fingerprint(tie), Canonical.Fingerprint(Merge([Original, unsafeFact])));

        var newer = Original with { EffectiveAt = At.AddMinutes(1) };
        var held = Merge([newer, unsafeFact]);
        Assert.Equal(unsafeFact.Consent, held.Consent);
        Assert.Equal(unsafeFact.Enrollment, held.Enrollment);
        Assert.Contains(revoked ? "consent_conflict" : "death_conflict", held.Holds);
        Assert.Null(held.SafetyBasis);
        Assert.Equal(revoked ? "revoked" : "deceased", held.PhoneBlock(At, Rules));
        Assert.False(held.Listed);
        Assert.Equal(Canonical.Fingerprint(held), Canonical.Fingerprint(Merge([unsafeFact, newer])));
    }

    [Fact]
    public void Claim_uses_service_year_and_only_qualified_evidence_can_close_a_distinct_gap()
    {
        var row = Original with { Gaps = ["CBP", "GSD", "GSD"] };
        var otherYear = Claim with { ServiceDate = Day.AddYears(-1) };
        var unmapped = Claim with { Code = "A1C-LAB", ClaimId = null };
        Assert.Equal(2, Merge([row], [unmapped, otherYear]).Score);
        var late = Claim with { ReceivedDate = Day.AddYears(1) };
        var result = Merge([row], [late, late, unmapped]);
        Assert.Equal(["GSD"], result.Gaps.Open);
        Assert.True(result.Listed);
        Assert.False(Merge([row], [Claim, Claim with { Code = "GSD", ClaimId = "E2" }]).Listed);
        Assert.False(Merge([row with { Gaps = [] }]).Listed);
    }

    [Fact]
    public void Reversal_only_reopens_the_last_qualifying_piece_of_evidence()
    {
        var other = Claim with { ClaimId = "E2" };
        var undo = Claim with { ClaimId = "R1", ReversesClaimId = "E1" };
        var undoOther = Claim with { ClaimId = "R2", ReversesClaimId = "E2" };
        Assert.Equal(1, Merge([Original], [undo, Claim, other]).Score);
        Assert.Equal(2, Merge([Original], [undoOther, other, Claim, undo]).Score);
        Assert.Contains("claim_conflict", Merge([Original], [undo]).Holds);
    }

    [Fact]
    public void Pending_is_not_excluded_and_review_is_not_phone_permission()
    {
        var pending = Original with { Enrollment = Enrollment.Pending };
        Assert.Null(Merge([pending]).PhoneBlock(At, Rules));
        var unknown = Merge([pending with { Consent = Consent.Unknown }]);
        Assert.True(unknown.Listed);
        Assert.Equal("consent_review", unknown.PhoneBlock(At, Rules));
        var bad = Merge([pending with { Phone = "invalid" }]);
        Assert.True(bad.Listed);
        Assert.Equal("unusable_phone", bad.PhoneBlock(At, Rules));
        var wrong = Merge([pending], outcomes:
        [
            new(pending.MemberId, new(At, Disposition.WrongNumber), pending.Phone),
            new(pending.MemberId, new(At.AddMinutes(1), Disposition.Reached), pending.Phone)
        ]);
        Assert.True(wrong.Listed);
        Assert.Equal("wrong_number", wrong.PhoneBlock(At, Rules));
    }
}
