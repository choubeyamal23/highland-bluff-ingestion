using System.Net.Http.Json;
using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;
using Microsoft.Extensions.DependencyInjection;
using static Highland.Tests.MergeTests;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    private static async Task<Snapshot> RawPagesAsync(object second, string pageDate, bool brokenClaims = false,
        DateOnly? firstDate = null)
    {
        var temp = Directory.CreateTempSubdirectory("highland-page-safety");
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "metadata.json"), Path.Combine(temp.FullName, "metadata.json"));
            var rows = Enumerable.Range(1, 50).Select(n => new
            {
                mbr_id = n == 1 ? Original.MemberId : $"ROW-{n}",
                outreach_consent = "granted", enrollment_status = "active", phone = Original.Phone,
                open_gaps = n == 1 ? new[] { "CBP" } : []
            });
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "members_page_1.json"), JsonSerializer.Serialize(new
            {
                snapshot_date = firstDate ?? Day, page = 1, page_size = 50, total_pages = 2, next_page = "/v1/members?page=2", data = rows
            }));
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "members_page_2.json"), JsonSerializer.Serialize(new
            {
                snapshot_date = pageDate, page = 2, page_size = 50, total_pages = 2, data = new[] { second }
            }));
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "recent_claims.json"), brokenClaims ? "{" : """{"data":[]}""");
            return await new FixtureFeed(temp.FullName).ReadAsync(default);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Broken_claims_cannot_bootstrap_a_single_page_or_hide_another_pages_stop()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var importer = app.Services.GetRequiredService<Ingestion>();
        var caller = new Caller(Access.Tenant, "practice");
        var broken = await RawPagesAsync(new { mbr_id = " test-a ", outreach_consent = "revoked" }, "2026-01-10", true);
        var blocked = await importer.ImportAsync(caller, broken, 1, default);
        Assert.Equal("full_snapshot_required", blocked.Error);
        Assert.Empty(await WorklistAsync(app.Client));
        var initial = await RawPagesAsync(new { mbr_id = "ROW-51", outreach_consent = "granted", enrollment_status = "active" },
            "2026-01-10");
        await importer.ImportAsync(caller, initial, null, default);
        Assert.Single(await WorklistAsync(app.Client));
        var replay = await importer.ImportAsync(caller, broken, 1, default);
        Assert.Equal("failed", replay.Status);
        Assert.Equal(0, replay.NewMemberFacts);
        Assert.Empty(await WorklistAsync(app.Client));
        var check = await PostAsync(app.Client, "/precontact", new { member_id = Original.MemberId });
        Assert.Equal("revoked", check.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("2026-01-12")]
    [InlineData("2026-01-08")]
    [InlineData("not-a-date")]
    public async Task Contradictory_page_keeps_its_own_safety_date_and_never_loses_a_stop(string date)
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original);
        var broken = await RawPagesAsync(new { mbr_id = Original.MemberId, outreach_consent = "revoked" }, date);
        Assert.True(broken.Incomplete);
        var importer = app.Services.GetRequiredService<Ingestion>();
        var caller = new Caller(Access.Tenant, "practice");
        await importer.ImportAsync(caller, broken, null, default);
        var later = Original with { Snapshot = Day.AddDays(1), EffectiveAt = At.AddDays(1) };
        await importer.ImportAsync(caller, SnapshotOf(later) with { Date = later.Snapshot }, null, default);
        var check = await PostAsync(app.Client, "/precontact", new { member_id = Original.MemberId });
        Assert.Equal("revoked", check.GetProperty("reason").GetString());
        var trace = await PostAsync(app.Client, "/admin/provenance", new { member_id = Original.MemberId });
        var stop = Assert.Single(trace.GetProperty("sources").EnumerateArray(), e => e.GetProperty("feed").GetString() == "safety");
        Assert.StartsWith(date == "not-a-date" ? "0001-01-01" : date, stop.GetProperty("effective_at").GetString());
        Assert.Empty(await WorklistAsync(app.Client));
    }

    [Fact]
    public async Task Failed_claims_cannot_restore_unknown_consent_or_an_unverified_phone_on_old_replay()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var importer = app.Services.GetRequiredService<Ingestion>();
        var caller = new Caller(Access.Tenant, "practice");
        var ids = new[] { "TEST-B", "TEST-C", "TEST-D", "TEST-E" };
        var initial = ids.Select((id, i) => Original with
        {
            MemberId = id, BirthYear = 1970 + i, Consent = i == 3 ? Consent.Unknown : Consent.Granted
        }).ToArray();
        await SeedAsync(app, initial);
        for (var i = 0; i < ids.Length; i++)
        {
            var singlePage = i == 1;
            var date = singlePage ? Day : Day.AddDays(1);
            var failed = await RawPagesAsync(new
            {
                mbr_id = ids[i], outreach_consent = i == 0 ? "unknown" : "granted",
                phone = i switch { 1 => "   ", 2 => "2025550102", _ => Original.Phone }
            }, date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), brokenClaims: true, firstDate: date);
            var report = await importer.ImportAsync(caller, failed, singlePage ? 1 : null, default);
            Assert.Equal("failed", report.Status);
            Assert.Equal(0, report.NewMemberFacts);
        }
        await SeedAsync(app, initial);
        Assert.Equal(4, (await WorklistAsync(app.Client)).Count);
        foreach (var id in ids)
        {
            var check = await PostAsync(app.Client, "/precontact", new { member_id = id });
            Assert.False(check.GetProperty("allowed").GetBoolean());
            Assert.Equal(JsonValueKind.Null, check.GetProperty("phone").ValueKind);
        }
        var trusted = initial[2] with { EffectiveAt = At.AddDays(2), Snapshot = Day.AddDays(2), Phone = "2025550102" };
        await importer.ImportAsync(caller, SnapshotOf(trusted) with { Date = trusted.Snapshot }, null, default);
        Assert.True((await PostAsync(app.Client, "/precontact", new { member_id = ids[2] })).GetProperty("allowed").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Withheld_new_alias_stop_blocks_only_corroborated_candidates_even_after_omission(bool deceased)
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var importer = app.Services.GetRequiredService<Ingestion>();
        var caller = new Caller(Access.Tenant, "practice");
        var target = Original with { FirstName = "Robert" };
        var household = target with { MemberId = "HOUSEHOLD", LastName = "Different" };
        await SeedAsync(app, target, household);
        var check = new { member_id = target.MemberId };
        Assert.True((await PostAsync(app.Client, "/precontact", check)).GetProperty("allowed").GetBoolean());
        var failed = await RawPagesAsync(new
        {
            mbr_id = " unseen ", first_name = "Bob", last_name = target.LastName, birth_year = target.BirthYear,
            phone = "(202) 555-0100", outreach_consent = deceased ? "granted" : "revoked",
            enrollment_status = deceased ? "deceased" : "active", care_manager = "not-published"
        }, "2026-01-11", brokenClaims: true, firstDate: Day.AddDays(1));
        var report = await importer.ImportAsync(caller, failed, null, default);
        Assert.Equal("failed", report.Status);
        Assert.Equal(0, report.NewMemberFacts);
        var member = await PostAsync(app.Client, "/members/lookup", check);
        Assert.Contains("unverified_alias_stop", member.GetProperty("holds").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(1, member.GetProperty("aliases").GetArrayLength());
        Assert.Equal("team-a", member.GetProperty("care_manager").GetString());
        Assert.Equal("granted", member.GetProperty("outreach_consent").GetString());
        using var absent = await app.Client.PostAsJsonAsync("/members/lookup", new { member_id = "UNSEEN" });
        Assert.Equal(System.Net.HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal(0, (await importer.ImportAsync(caller, failed, null, default)).Changed);

        var clean = SnapshotOf(target, household) with { Date = Day.AddDays(2) };
        await importer.ImportAsync(caller, clean, null, default);
        Assert.Equal(household.MemberId, Id(Assert.Single(await WorklistAsync(app.Client))));
        Assert.False((await PostAsync(app.Client, "/precontact", check)).GetProperty("allowed").GetBoolean());
        var unaffected = await PostAsync(app.Client, "/precontact", new { member_id = household.MemberId });
        Assert.True(unaffected.GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task Rejected_wrong_number_suppresses_only_the_observed_phone_after_recovery()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var importer = app.Services.GetRequiredService<Ingestion>();
        var broken = await RawPagesAsync(new
        {
            mbr_id = "test-a", outreach_consent = "granted", phone = "(202) 555-0100", last_contact_at = "2026-01-11T00:00:00Z",
            last_contact_outcome = "wrong_number", open_gaps = 7
        }, "2026-01-10");
        Assert.Equal("invalid_gaps", Assert.Single(broken.Rejections).Reason);
        await importer.ImportAsync(new(Access.Tenant, "practice"), broken, null, default);
        await SeedAsync(app, Original);
        var member = Assert.Single(await WorklistAsync(app.Client));
        Assert.Equal("wrong_number", member.GetProperty("phone_block").GetString());
        var request = new { member_id = Original.MemberId };
        Assert.False((await PostAsync(app.Client, "/precontact", request)).GetProperty("allowed").GetBoolean());
        await SeedAsync(app, Original with { Phone = "2025550101", EffectiveAt = At.AddDays(2) });
        Assert.True((await PostAsync(app.Client, "/precontact", request)).GetProperty("allowed").GetBoolean());
    }
}
