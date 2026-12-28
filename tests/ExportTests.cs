using System.Text.Json;
using System.Text.Json.Nodes;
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
    public async Task Broken_page_chains_stop_traversal_but_a_bad_row_only_rejects_that_row()
    {
        var temp = Directory.CreateTempSubdirectory("highland-feed-test");
        try
        {
            foreach (var file in new[] { "metadata.json", "members_page_1.json", "members_page_2.json",
                "members_page_3.json", "recent_claims.json" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", file), Path.Combine(temp.FullName, file));
            var feed = new FixtureFeed(temp.FullName);
            var path = Path.Combine(temp.FullName, "members_page_2.json");
            var page = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            page["data"]![4]!["outreach_consent"] = "unrecognized";
            await File.WriteAllTextAsync(path, page.ToJsonString());
            var partial = await feed.ReadAsync(default);
            Assert.False(partial.Incomplete);
            Assert.Equal(122, partial.Facts.Count);
            var issue = Assert.Single(partial.Rejections);
            Assert.True(issue.MemberId is not null && issue.Reason == "invalid_consent");

            page["next_page"] = "/v1/members?page=2";
            await File.WriteAllTextAsync(path, page.ToJsonString());
            var broken = await feed.ReadAsync(default);
            Assert.True(broken.Incomplete);
            Assert.Equal(50, broken.Facts.Count);
            Assert.Equal("page_discontinuity", Assert.Single(broken.Rejections).Reason);
            await File.WriteAllTextAsync(path, "{");
            Assert.Equal("invalid_json", Assert.Single((await feed.ReadAsync(default)).Rejections).Reason);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Dictionary_requires_the_supported_version_pagination_and_fields()
    {
        var original = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "metadata.json"));
        HighlandExport.CheckDictionary(JsonSerializer.Deserialize<JsonElement>(original));
        foreach (var change in new Action<JsonNode>[]
        {
            n => n["api_version"] = "unsupported",
            n => n["pagination"]!["style"] = "cursor",
            n => n["pagination"]!["page_size"] = 25,
            n => n["fields"]!.AsObject().Remove("outreach_consent")
        })
        {
            var dictionary = JsonNode.Parse(original)!;
            change(dictionary);
            Assert.Throws<InvalidFeed>(() => HighlandExport.CheckDictionary(JsonSerializer.SerializeToElement(dictionary)));
        }
    }

    [Fact]
    public void Optional_risk_is_not_an_eligibility_or_ranking_rule()
    {
        Assert.Equal(99, Member("""{"mbr_id":"T","risk_tier":99,"outreach_consent":"unknown"}""").RiskTier);
        var row = Member("""{"mbr_id":"T","risk_tier":"novel","open_gaps":["CBP"],"outreach_consent":"unknown"}""");
        var data = new RecordSet();
        data.Members.Add(row);
        var member = Assert.Single(Reconciliation.Build(MergeTests.Rules, data));
        Assert.True(member.Listed);
        Assert.Equal(1, member.Score);
        Assert.Contains("invalid_risk_tier", member.ReviewReasons);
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
        var update = Member($$"""{"mbr_id":"test-a","phone":{{json}},"outreach_consent":"granted"}""") with { EffectiveAt = good.EffectiveAt.AddDays(1) };
        var missing = Member("""{"mbr_id":"test-a","phone":null,"outreach_consent":"granted"}""") with { EffectiveAt = update.EffectiveAt };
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
    [InlineData("""{"mbr_id":"T","outreach_consent":"unknown","last_contact_at":"2026-01-01T00:00:00","last_contact_outcome":"reached"}""")]
    [InlineData("""{"mbr_id":"T","outreach_consent":"unknown","last_contact_outcome":"wrong_number"}""")]
    [InlineData("""{"mbr_id":"T","outreach_consent":"unknown","birth_year":"bad"}""")]
    [InlineData("""{"mbr_id":"T","outreach_consent":"unknown","first_name":"a\nb"}""")]
    [InlineData("""{"mbr_id":"T","outreach_consent":"unknown","open_gaps":[42]}""")]
    public void Invalid_rows_are_not_coerced_to_safe_values(string json) =>
        Assert.Throws<InvalidFeed>(() => Member(json));
}
