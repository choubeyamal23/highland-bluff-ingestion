using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Domain;
using static Highland.Tests.MergeTests;

namespace Highland.Tests;

public sealed class ReviewClockTests
{
    [Theory]
    [InlineData("2026-01-09T23:00:00Z", true, "2026-01-12T19:00:00Z")]
    [InlineData("2026-01-09T23:00:00Z", false, "2026-01-12T23:00:00Z")]
    [InlineData("2026-01-10T12:00:00Z", true, "2026-01-12T21:00:00Z")]
    [InlineData("2026-01-12T07:00:00Z", false, "2026-01-13T01:00:00Z")]
    [InlineData("2026-03-06T23:00:00Z", true, "2026-03-09T18:00:00Z")]
    [InlineData("2026-10-30T22:00:00Z", true, "2026-11-02T19:00:00Z")]
    public void Targets_exclude_weekends_and_closed_hours_across_Pacific_clock_changes(string start, bool safety, string expected)
    {
        var due = ReviewClock.DueAt(Canonical.Instant(start)!.Value, safety);
        Assert.Equal(Canonical.Instant(expected), due);
        Assert.Equal(TimeSpan.Zero, due.Offset);
    }
}

public sealed partial class ServiceTests
{
    [Fact]
    public async Task Reversing_an_auto_link_partitions_outcomes_and_requires_separate_authority_to_release_a_hold()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var alias = Original with { MemberId = "TEST-B" };
        await SeedAsync(app, Original, alias);
        await PostAsync(app.Client, "/outcomes", new
        {
            member_id = alias.MemberId, idempotency_key = Guid.NewGuid(), outcome = "no_answer",
            occurred_at = DateTimeOffset.UtcNow
        });
        var lookup = new { member_id = Original.MemberId };
        var merged = await PostAsync(app.Client, "/members/lookup", lookup);
        var version = merged.GetProperty("version_id");
        await PostAsync(app.Client, "/admin/identity", new
        {
            lookup.member_id, other_id = alias.MemberId, version_id = version, other_version_id = version, decision = "separate"
        });
        Assert.Empty(await WorklistAsync(app.Client));
        var history = await PostAsync(app.Client, "/outcomes/history", lookup);
        Assert.Equal(0, history.GetProperty("items").GetArrayLength());
        var otherHistory = await PostAsync(app.Client, "/outcomes/history", new { member_id = alias.MemberId });
        Assert.Equal(1, otherHistory.GetProperty("items").GetArrayLength());
        var cases = await PostAsync(app.Client, "/admin/reviews", new { safety = true });
        Assert.Equal(2, cases.GetProperty("items").GetArrayLength());
        var item = cases.GetProperty("items")[0];
        var review = new { lookup.member_id, version_id = item.GetProperty("version_id"), reason = "safety_confirmation" };
        using var refused = await app.Client.PostAsJsonAsync("/admin/confirm-safety", review);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var cannotAcknowledge = await app.Client.PostAsJsonAsync("/admin/reviews/acknowledge", review);
        Assert.Equal(HttpStatusCode.Conflict, cannotAcknowledge.StatusCode);
        await app.AuthorizeAsync(lead: true);
        using var stale = await app.Client.PostAsJsonAsync("/admin/confirm-safety", review with { version_id = version });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await PostAsync(app.Client, "/admin/confirm-safety", review);
        Assert.Equal(Original.MemberId, Id(Assert.Single(await WorklistAsync(app.Client))));
        await SeedAsync(app, Original, alias);
        Assert.Single(await WorklistAsync(app.Client));
        await SeedAsync(app, Original with { EffectiveAt = At.AddDays(-1), Consent = Consent.Revoked });
        Assert.Empty(await WorklistAsync(app.Client));
    }

    [Fact]
    public async Task Routine_acknowledgment_does_not_clear_a_phone_block_or_cross_tenant_boundaries()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original with { Phone = "" });
        var review = (await PostAsync(app.Client, "/admin/reviews", new { safety = false })).GetProperty("items")[0];
        var action = new
        {
            member_id = Id(review), version_id = review.GetProperty("version_id"), reason = review.GetProperty("reason")
        };
        using var other = await app.SecondTenantAsync();
        using var absent = await other.PostAsJsonAsync("/admin/reviews/acknowledge", action);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        await PostAsync(app.Client, "/admin/reviews/acknowledge", action);
        Assert.Equal(0, (await PostAsync(app.Client, "/admin/reviews", new { })).GetProperty("items").GetArrayLength());
        var check = await PostAsync(app.Client, "/precontact", new { action.member_id });
        Assert.False(check.GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task Practice_staff_can_disambiguate_candidates_but_not_force_an_unrelated_pair()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original, Original with { MemberId = "TEST-B" }, Original with { MemberId = "TEST-C" },
            Original with { MemberId = "TEST-D", BirthYear = 1970 });
        var queue = await PostAsync(app.Client, "/admin/reviews", new { });
        var items = queue.GetProperty("items");
        Assert.Equal(3, items.GetArrayLength());
        Assert.Single(await WorklistAsync(app.Client));
        var action = new
        {
            member_id = Id(items[0]), other_id = Id(items[1]), version_id = items[0].GetProperty("version_id"),
            other_version_id = items[1].GetProperty("version_id"), decision = "link"
        };
        var unrelated = await PostAsync(app.Client, "/members/lookup", new { member_id = "TEST-D" });
        using var invalid = await app.Client.PostAsJsonAsync("/admin/identity",
            action with { other_id = "TEST-D", other_version_id = unrelated.GetProperty("version_id") });
        Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);
        await PostAsync(app.Client, "/admin/identity", action);
        Assert.Equal(3, (await WorklistAsync(app.Client)).Count);
        var merged = await PostAsync(app.Client, "/members/lookup", new { action.member_id });
        Assert.Equal(2, merged.GetProperty("aliases").GetArrayLength());
    }
}
