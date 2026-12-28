using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;

namespace Highland.Tests;

public sealed class ExportTests
{
    private static readonly DateOnly Snapshot = new(2026, 1, 1);
    private static MemberFact Member(string json) =>
        HighlandExport.Member(JsonSerializer.Deserialize<JsonElement>(json), Snapshot);

    [Fact]
    public async Task Attached_pages_are_complete_and_all_rows_map()
    {
        var batch = await new FixtureFeed(Path.Combine(AppContext.BaseDirectory, "fixtures"))
            .ReadAsync(CancellationToken.None);
        Assert.True(batch.Rejections.Count == 0, string.Join(',', batch.Rejections.Select(r => r.Reason)));
        Assert.Equal(new DateOnly(2026, 12, 21), batch.Date);
        var members = batch.Facts.Where(f => f.Feed == HighlandExport.Members).ToArray();
        Assert.Equal([50, 50, 15], members.GroupBy(m => m.Page).Select(g => g.Count()));
        Assert.Equal(115, members.Select(m => m.MemberId).Distinct().Count());
        Assert.Equal(8, batch.Facts.Count(f => f.Feed == HighlandExport.Claims));
    }

    [Fact]
    public void Fingerprint_ignores_transport_order_identifier_case_and_offset_but_not_corrections()
    {
        var a = Member("""
            {"mbr_id":" test-a ","open_gaps":["GSD","cbp","CBP"],"last_contact_outcome":"no_answer",
             "last_contact_at":"2025-12-31T19:00:00-05:00","outreach_consent":"granted"}
            """);
        var b = Member("""
            {"outreach_consent":"granted","last_contact_at":"2026-01-01T00:00:00Z",
             "open_gaps":["CBP","GSD"],"mbr_id":"TEST-A","last_contact_outcome":"no_answer"}
            """);
        Assert.Equal(Canonical.Fingerprint(a), Canonical.Fingerprint(b));
        Assert.NotEqual(Canonical.Fingerprint(a), Canonical.Fingerprint(b with { Consent = Consent.Revoked }));
        var claim = HighlandExport.Claim(JsonSerializer.Deserialize<JsonElement>("""
            {"mbr_id":" test-A","code":"cbp", "service_date":"2025-12-31","received_date":"2026-01-01"}
            """));
        Assert.Equal(a.MemberId, claim.MemberId);
        Assert.Equal("CBP", claim.Code);
    }

    [Theory]
    [InlineData("\"   \"")]
    [InlineData("\"no number\"")]
    [InlineData("123")]
    [InlineData("\"+1202555010\"")]
    public void Explicit_bad_phone_prevents_linking_and_supersedes_a_good_number_without_exclusion(string json)
    {
        var good = MergeTests.Original;
        var update = Member($$"""{"mbr_id":"test-a","phone":{{json}}}""") with { EffectiveAt = good.EffectiveAt.AddDays(1) };
        var missing = Member("""{"mbr_id":"test-a","phone":null}""") with { EffectiveAt = update.EffectiveAt };
        Assert.Null(missing.Phone);
        Assert.NotNull(new MemberMerge([good, missing]).Identity(MergeTests.Rules));
        var merge = new MemberMerge([update, good]);
        Assert.Null(merge.Identity(MergeTests.Rules));
        var result = merge.Resolve(MergeTests.Rules, [], [], [], [], new HashSet<string>(), []);
        Assert.True(result.Listed);
        Assert.Equal("unusable_phone", result.PhoneBlock(MergeTests.At, MergeTests.Rules));
    }

    [Theory]
    [InlineData("""{"mbr_id":"  "}""")]
    [InlineData("""{"mbr_id":"T","outreach_consent":"yes"}""")]
    [InlineData("""{"mbr_id":"T","last_contact_at":"2026-01-01T00:00:00","last_contact_outcome":"reached"}""")]
    [InlineData("""{"mbr_id":"T","last_contact_outcome":"wrong_number"}""")]
    [InlineData("""{"mbr_id":"T","birth_year":"bad"}""")]
    [InlineData("""{"mbr_id":"T","first_name":"a\nb"}""")]
    [InlineData("""{"mbr_id":"T","open_gaps":[42]}""")]
    public void Invalid_rows_are_not_coerced_to_safe_values(string json) =>
        Assert.Throws<InvalidFeed>(() => Member(json));
}
