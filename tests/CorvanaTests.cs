using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;

namespace Highland.Tests;

public sealed class CorvanaTests
{
    [Theory]
    [InlineData(ExportMode.V1, 115, 0)]
    [InlineData(ExportMode.V2, 0, 5)]
    [InlineData(ExportMode.Both, 115, 5)]
    public async Task Each_file_selection_is_pinned_and_reads_shared_claims_once(ExportMode mode, int v1, int v2)
    {
        var feed = new FixtureFeed(Path.Combine(AppContext.BaseDirectory, "fixtures"));
        var batch = await feed.ReadAsync(default, mode);
        Assert.True(batch.PublicFixture);
        Assert.True(batch.Rejections.Count == 0);
        Assert.Equal(v1, batch.Facts.Count(e => e.Feed == HighlandExport.Members && e.SchemaVersion == 1));
        Assert.Equal(v2, batch.Facts.Count(e => e.Feed == HighlandExport.Members && e.SchemaVersion == 2));
        Assert.Equal(8, batch.Facts.Count(e => e.Feed == HighlandExport.Claims));
        Assert.False((batch with { Mode = mode == ExportMode.V1 ? ExportMode.V2 : ExportMode.V1 }).PublicFixture);
    }

    [Fact]
    public async Task V2_envelope_drift_fails_closed_and_never_follows_untrusted_continuations()
    {
        var temp = Directory.CreateTempSubdirectory("corvana-v2-envelope");
        try
        {
            var feed = new FixtureFeed(temp.FullName);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "metadata.json"),
                Path.Combine(temp.FullName, "metadata.json"));
            foreach (var envelope in new[]
            {
                new { schema_version = 3, page = 1, total_pages = 1, next_page = "", data = await RowsAsync() },
                new { schema_version = 2, page = 1, total_pages = 1, next_page = "unexpected", data = await RowsAsync() }
            })
            {
                await File.WriteAllBytesAsync(Path.Combine(temp.FullName, "members_v2_overlap.json"),
                    JsonSerializer.SerializeToUtf8Bytes(envelope));
                var broken = await feed.ReadAsync(default, ExportMode.V2);
                Assert.True(broken.Incomplete);
                Assert.False(broken.PublicFixture);
                Assert.True(broken.Facts.Count == 0);
                Assert.Equal(HighlandExport.MembersV2, Assert.Single(broken.Rejections).Feed);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    internal static async Task<JsonElement[]> RowsAsync()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "members_v2_overlap.json");
        var envelope = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllBytesAsync(path));
        return envelope.GetProperty("data").EnumerateArray().ToArray();
    }

    [Fact]
    public async Task All_five_v2_events_map_using_source_time_and_short_numbers_never_authorize_phone()
    {
        var rows = await RowsAsync();
        Assert.Equal(5, rows.Length);
        var members = rows.Select(CorvanaV2.Member).ToArray();
        Assert.Equal(5, members.Select(m => m.MemberId).Distinct().Count());
        Assert.Equal(1, members.Count(m => m.Consent == Consent.Revoked));
        Assert.Equal(1, members.Count(m => m.Enrollment == Enrollment.Deceased && m.Consent == Consent.Unknown));
        Assert.Equal(1, members.Count(m => m.LastContact?.Outcome == Disposition.Voicemail));
        Assert.Equal(1, members.Count(m => m.LastContact is null));
        Assert.Equal(1, members.Count(m => m.ClosedGaps?.Length == 1 && m.Gaps.Length == 0));
        foreach (var (row, member) in rows.Zip(members))
        {
            Assert.True(member.EffectiveAt == row.GetProperty("source_updated_at").GetDateTimeOffset());
            Assert.True(member.FirstName == row.GetProperty("name").GetProperty("given").GetString());
            Assert.True(member.LastName == row.GetProperty("name").GetProperty("family").GetString());
            Assert.True(member.RiskTier == row.GetProperty("risk").GetProperty("tier").GetInt32());
            Assert.True(member.PreferredLanguage == row.GetProperty("lang").GetString());
            Assert.Null(Canonical.Phone(member.Phone));
        }
    }

    [Fact]
    public void V2_measures_close_and_reopen_per_year_without_dropping_omitted_gaps()
    {
        var original = MergeTests.Original;
        var at = original.EffectiveAt.AddDays(1);
        var closed = original with { Snapshot = original.Snapshot.AddDays(1), EffectiveAt = at,
            Gaps = [], ClosedGaps = ["GSD"] };
        var sameTime = closed with { Gaps = ["GSD"], ClosedGaps = null };
        var reopened = sameTime with { EffectiveAt = at.AddHours(1) };
        var omitted = original with { EffectiveAt = at.AddDays(2), Gaps = [] };
        string[] Open(params MemberFact[] events) => GapReconciliation.Evaluate(MergeTests.Rules, events, []).Open;
        Assert.Equal(["CBP"], Open(original, closed, omitted));
        Assert.Equal(["CBP"], Open(sameTime, closed, original));
        Assert.Equal(["CBP", "GSD"], Open(closed, reopened, original, omitted));
        Assert.Equal(["CBP", "GSD"], Open(original, closed with { Snapshot = closed.Snapshot.AddYears(1) }));
    }

    [Fact]
    public void V2_open_after_service_day_reopens_but_same_day_claim_wins_regardless_of_receipt()
    {
        var open = MergeTests.Original with { EffectiveAt = MergeTests.At.AddHours(22) };
        var qualifying = MergeTests.Claim with { ReceivedDate = MergeTests.Day.AddMonths(3) };
        var older = qualifying with { ServiceDate = MergeTests.Day.AddDays(-1) };
        Assert.Equal(["GSD"], GapReconciliation.Evaluate(MergeTests.Rules, [open], [qualifying]).Open);
        Assert.Equal(["CBP", "GSD"], GapReconciliation.Evaluate(MergeTests.Rules, [open], [older]).Open);
        var reverse = qualifying with { ReversesClaimId = qualifying.ClaimId, ClaimId = "R" };
        var explicitClose = open with { Gaps = [], ClosedGaps = ["CBP"] };
        Assert.Equal(["GSD"], GapReconciliation.Evaluate(MergeTests.Rules, [open, explicitClose], [qualifying, reverse]).Open);
    }

    [Fact]
    public void Equivalent_shapes_and_padded_v2_keys_produce_the_same_canonical_event()
    {
        var before = HighlandExport.Member(JsonSerializer.Deserialize<JsonElement>("""
            {"mbr_id":"ROW-A","outreach_consent":"granted","enrollment_status":"active",
             "first_name":"Example","risk_tier":3,"open_gaps":["GSD","CBP"]}
            """), new DateOnly(2026, 12, 21));
        var after = CorvanaV2.Member(JsonSerializer.Deserialize<JsonElement>("""
            {"member_id":"  rOw-a  ","source_updated_at":"2026-12-21T00:00:00Z","name":{"given":"Example"},
             "risk":{"tier":3},"consent":{"outreach":"GRANTED"},"status":"ACTIVE","last_contact":null,
             "gaps":[{"measure":"cbp","status":"open"},{"measure":"GSD","status":"open"}]}
            """));
        Assert.Equal(Canonical.Fingerprint(before), Canonical.Fingerprint(after));
    }

    [Theory]
    [InlineData("null", "ACTIVE", "2026-12-22T00:00:00Z")]
    [InlineData("""{"outreach":"YES"}""", "ACTIVE", "2026-12-22T00:00:00Z")]
    [InlineData("""{"outreach":"GRANTED"}""", "UNKNOWN", "2026-12-22T00:00:00Z")]
    [InlineData("""{"outreach":"GRANTED"}""", "ACTIVE", "2026-12-22T00:00:00")]
    public void Malformed_v2_safety_or_time_is_not_contactable(string consent, string status, string time)
    {
        var raw = $$"""{"member_id":"ROW-A","status":"{{status}}","consent":{{consent}},"source_updated_at":"{{time}}"}""";
        Assert.Throws<InvalidFeed>(() => CorvanaV2.Member(JsonSerializer.Deserialize<JsonElement>(raw)));
    }
}
