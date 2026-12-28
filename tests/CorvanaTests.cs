using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;

namespace Highland.Tests;

public sealed class CorvanaTests
{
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
