using System.Text.Json;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    // Read the supplied values independently of the production adapter and merge code.
    private static async Task<Dictionary<string, JsonElement>> SourceRowsAsync()
    {
        var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        for (var page = 1; page <= 3; page++)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "fixtures", $"members_page_{page}.json");
            var export = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllBytesAsync(path));
            foreach (var row in export.GetProperty("data").EnumerateArray())
                rows.Add(row.GetProperty("mbr_id").GetString()!, row);
        }
        return rows;
    }

    [Fact]
    public async Task Fixture_consent_and_wrong_number_intersections_never_guess_phone_permission()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        var source = await SourceRowsAsync();
        var listed = await WorklistAsync(app.Client);
        int wrong = 0, unknown = 0, both = 0, pending = 0, permitted = 0;
        foreach (var member in listed)
        {
            var row = source[Id(member)];
            var badNumber = row.GetProperty("last_contact_outcome").GetString() == "wrong_number";
            var notAsked = row.GetProperty("outreach_consent").GetString() == "unknown";
            var awaitingEnrollment = row.GetProperty("enrollment_status").GetString() == "pending";
            if (badNumber) wrong++;
            if (notAsked) unknown++;
            if (badNumber && notAsked) both++;
            if (awaitingEnrollment) pending++;
            var flags = member.GetProperty("review_reasons").EnumerateArray().Select(v => v.GetString()).ToHashSet();
            Assert.Equal(badNumber, flags.Contains("wrong_number"));
            Assert.Equal(notAsked, flags.Contains("consent_review"));
            Assert.Equal(awaitingEnrollment, member.GetProperty("enrollment_status").GetString() == "pending");
            var check = await PostAsync(app.Client, "/precontact", new
            {
                member_id = Id(member), version_id = member.GetProperty("version_id")
            });
            var expected = row.GetProperty("outreach_consent").GetString() == "granted" && !badNumber;
            Assert.Equal(expected, check.GetProperty("allowed").GetBoolean());
            Assert.Equal(expected, member.GetProperty("phone_block").ValueKind == JsonValueKind.Null);
            if (expected)
            {
                permitted++;
                var digits = new string(row.GetProperty("phone").GetString()!.Where(char.IsAsciiDigit).ToArray());
                Assert.True(digits == check.GetProperty("phone").GetString());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, check.GetProperty("phone").ValueKind);
                Assert.Equal(notAsked ? "consent_review" : "wrong_number", check.GetProperty("reason").GetString());
            }
        }
        Assert.Equal((12, 24, 4, 3, 63), (wrong, unknown, both, pending, permitted));
    }

    [Fact]
    public async Task Fixture_shared_phone_search_keeps_each_mixed_consent_household_member_independent()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        var source = await SourceRowsAsync();
        var mixed = source.GroupBy(pair => pair.Value.GetProperty("phone").GetString()!)
            .Where(group => group.Any(p => p.Value.GetProperty("outreach_consent").GetString() == "revoked")
                && group.Any(p => p.Value.GetProperty("outreach_consent").GetString() == "granted")).ToArray();
        Assert.Equal(7, mixed.Length);
        Assert.Equal(19, mixed.Sum(group => group.Count()));
        foreach (var group in mixed)
        {
            var term = new string(group.Key.Where(char.IsAsciiDigit).ToArray());
            var search = await PostAsync(app.Client, "/members/search", new { term });
            var matches = search.GetProperty("items").EnumerateArray().ToArray();
            // These seven clusters contain no confirmed nickname pair.
            Assert.True(matches.Select(Id).SequenceEqual(group.Select(p => p.Key).Order(StringComparer.Ordinal)));
            foreach (var match in matches)
            {
                var consent = source[Id(match)].GetProperty("outreach_consent").GetString();
                Assert.Equal(consent, match.GetProperty("outreach_consent").GetString());
                var lookup = new { member_id = Id(match) };
                var detail = await PostAsync(app.Client, "/members/lookup", lookup);
                Assert.Equal(1, detail.GetProperty("aliases").GetArrayLength());
                Assert.True(detail.GetProperty("aliases")[0].GetString() == Id(match));
                if (consent != "revoked")
                    continue;
                Assert.False(match.GetProperty("listed").GetBoolean());
                var check = await PostAsync(app.Client, "/precontact", lookup);
                Assert.Equal("revoked", check.GetProperty("reason").GetString());
                Assert.Equal(JsonValueKind.Null, check.GetProperty("phone").ValueKind);
            }
        }
    }

    [Fact]
    public async Task Fixture_languages_preserve_rank_and_source_contact_anomalies_remain_visible()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var ingest = await PostAsync(app.Client, "/ingest", new { version = "v1" });
        var snapshot = DateOnly.ParseExact(ingest.GetProperty("snapshot_date").GetString()!, "yyyy-MM-dd");
        var source = await SourceRowsAsync();
        var all = await WorklistAsync(app.Client);
        var partitions = new HashSet<string>();
        foreach (var (language, size) in new[] { ("en", 66), ("es", 24), ("zh", 3), ("vi", 2) })
        {
            var page = await WorklistAsync(app.Client, language: language, limit: 2);
            var expected = all.Where(m => source[Id(m)].GetProperty("preferred_language").GetString() == language);
            Assert.Equal(size, page.Count);
            Assert.True(page.Select(Id).SequenceEqual(expected.Select(Id)));
            foreach (var member in page)
            {
                Assert.True(partitions.Add(Id(member)));
                Assert.Equal(language, member.GetProperty("preferred_language").GetString());
                Assert.Equal(language != "en", member.GetProperty("language_support_required").GetBoolean());
            }
        }
        Assert.True(partitions.SetEquals(all.Select(Id)));

        int missing = 0, later = 0, hyphenated = 0;
        foreach (var (id, row) in source)
        {
            var first = row.GetProperty("first_name").GetString()!;
            if (first.Contains('-'))
            {
                hyphenated++;
                var search = await PostAsync(app.Client, "/members/search", new { term = first });
                Assert.Equal(1, search.GetProperty("items").EnumerateArray().Count(m => Id(m) == id));
            }
            var contact = row.GetProperty("last_contact_at");
            if (contact.ValueKind == JsonValueKind.Null)
            {
                missing++;
                var member = await PostAsync(app.Client, "/members/lookup", new { member_id = id });
                Assert.Equal(JsonValueKind.Null, member.GetProperty("last_contact_at").ValueKind);
                Assert.Equal(JsonValueKind.Null, member.GetProperty("last_contact_outcome").ValueKind);
            }
            else if (DateOnly.FromDateTime(contact.GetDateTimeOffset().UtcDateTime) > snapshot)
            {
                later++;
                var member = await PostAsync(app.Client, "/members/lookup", new { member_id = id });
                Assert.True(contact.GetDateTimeOffset() == member.GetProperty("last_contact_at").GetDateTimeOffset());
                Assert.Equal(row.GetProperty("last_contact_outcome").GetString(), member.GetProperty("last_contact_outcome").GetString());
                Assert.Contains("contact_after_snapshot", member.GetProperty("review_reasons").EnumerateArray().Select(v => v.GetString()));
            }
        }
        Assert.Equal((18, 2, 1), (missing, later, hyphenated));
    }
}
