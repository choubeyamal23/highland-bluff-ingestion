using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Domain;
using static Highland.Tests.MergeTests;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task An_incompatible_year_cannot_serve_or_write_an_alternate_projection_and_rollback_keeps_opt_out()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original with { EffectiveAt = At.AddYears(-10) });
        var request = new
        {
            member_id = Original.MemberId, idempotency_key = Guid.NewGuid(),
            outcome = "opt_out", occurred_at = DateTimeOffset.UtcNow
        };
        await PostAsync(app.Client, "/outcomes", request);
        var bearer = app.Client.DefaultRequestHeaders.Authorization;
        await app.RestartAsync(Rules.Year + 1);
        app.Client.DefaultRequestHeaders.Authorization = bearer;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Client.GetAsync("/ready")).StatusCode);
        using var read = await app.Client.PostAsJsonAsync("/precontact", new { request.member_id });
        using var write = await app.Client.PostAsJsonAsync("/outcomes", request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, write.StatusCode);
        await app.RestartAsync();
        await app.AuthorizeAsync();
        Assert.Empty(await WorklistAsync(app.Client));
        var check = await PostAsync(app.Client, "/precontact", new { request.member_id });
        Assert.Equal("revoked", check.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Concurrent_outcome_retries_record_once_and_history_survives_restart_and_snapshot_replay()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var row = Original with { EffectiveAt = At.AddYears(-10) };
        await SeedAsync(app, row, row with { MemberId = "TEST-B" });
        var key = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var request = new { member_id = " test-b ", idempotency_key = key, outcome = "wrong_number", occurred_at = now };
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PostAsync(app.Client, "/outcomes", request)));
        Assert.Single(responses, r => r.GetProperty("status").GetString() == "recorded");
        Assert.Single(responses.Select(r => r.GetProperty("entry_id").GetGuid()).Distinct());
        using var conflict = await app.Client.PostAsJsonAsync("/outcomes", request with { outcome = "reached" });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var retry = await PostAsync(app.Client, "/outcomes", request with
        {
            member_id = "TEST-B", occurred_at = now.ToOffset(TimeSpan.FromHours(-5))
        });
        Assert.Equal("replayed", retry.GetProperty("status").GetString());

        await PostAsync(app.Client, "/outcomes", request with
        {
            idempotency_key = Guid.NewGuid(), outcome = "voicemail", occurred_at = now.AddDays(-1)
        });
        var baseline = await BusinessDigestAsync(app);
        await app.RestartAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, row, row with { MemberId = "TEST-B" });
        Assert.Equal(baseline, await BusinessDigestAsync(app));
        var lookup = new { member_id = "TEST-A" };
        var first = await PostAsync(app.Client, "/outcomes/history", new { lookup.member_id, limit = 1 });
        Assert.Equal("wrong_number", first.GetProperty("items")[0].GetProperty("outcome").GetString());
        var second = await PostAsync(app.Client, "/outcomes/history", new { lookup.member_id, after = first.GetProperty("next") });
        Assert.Equal("voicemail", second.GetProperty("items")[0].GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next").ValueKind);
        var member = await PostAsync(app.Client, "/members/lookup", lookup);
        Assert.Equal("wrong_number", member.GetProperty("last_contact_outcome").GetString());
        Assert.Equal("wrong_number", member.GetProperty("phone_block").GetString());
        Assert.Single(await WorklistAsync(app.Client));
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
        Assert.Equal(2, status.GetProperty("counts").GetProperty("outcomes").GetInt32());
        using var other = await app.SecondTenantAsync();
        using var hidden = await other.PostAsJsonAsync("/outcomes", request);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var history = await other.PostAsJsonAsync("/outcomes/history", lookup);
        Assert.Equal(HttpStatusCode.NotFound, history.StatusCode);
    }

    [Theory]
    [InlineData("opt_out", "revoked")]
    [InlineData("reported_deceased", "deceased")]
    public async Task Safety_dispositions_remove_members_immediately_without_erasing_history(string outcome, string block)
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        await SeedAsync(app, Original with { EffectiveAt = At.AddYears(-10) });
        var request = new { member_id = "TEST-A", idempotency_key = Guid.NewGuid(), outcome, occurred_at = DateTimeOffset.UtcNow };
        await PostAsync(app.Client, "/outcomes", request);
        Assert.Empty(await WorklistAsync(app.Client));
        var check = await PostAsync(app.Client, "/precontact", new { request.member_id });
        Assert.False(check.GetProperty("allowed").GetBoolean());
        Assert.Equal(block, check.GetProperty("reason").GetString());
        var history = await PostAsync(app.Client, "/outcomes/history", new { request.member_id });
        Assert.Equal(1, history.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Shared_phone_wrong_number_then_opt_out_and_replay_leave_the_other_person_unchanged()
    {
        await using var app = await pg.CreateAsync();
        await app.AuthorizeAsync();
        var a = Original with { EffectiveAt = At.AddYears(-10) };
        var b = a with { MemberId = "TEST-B", BirthYear = 1972 };
        await SeedAsync(app, a, b);
        var other = new { member_id = b.MemberId };
        var version = (await PostAsync(app.Client, "/members/lookup", other)).GetProperty("version_id").GetGuid();
        async Task AssertOtherUnchanged()
        {
            var check = await PostAsync(app.Client, "/precontact", other);
            Assert.True(check.GetProperty("allowed").GetBoolean());
            Assert.Equal(version, check.GetProperty("version_id").GetGuid());
            var history = await PostAsync(app.Client, "/outcomes/history", other);
            Assert.Equal(0, history.GetProperty("items").GetArrayLength());
        }
        await AssertOtherUnchanged();
        var now = DateTimeOffset.UtcNow;
        foreach (var outcome in new[] { "wrong_number", "opt_out" })
        {
            var request = new
            {
                member_id = a.MemberId, idempotency_key = Guid.NewGuid(), outcome,
                occurred_at = outcome == "wrong_number" ? now.AddMinutes(-1) : now
            };
            var saved = await PostAsync(app.Client, "/outcomes", request);
            var retry = await PostAsync(app.Client, "/outcomes", request with { member_id = $" {a.MemberId.ToLowerInvariant()} " });
            Assert.Equal("replayed", retry.GetProperty("status").GetString());
            Assert.Equal(saved.GetProperty("entry_id").GetGuid(), retry.GetProperty("entry_id").GetGuid());
            var check = await PostAsync(app.Client, "/precontact", new { request.member_id });
            Assert.Equal(outcome == "wrong_number" ? "wrong_number" : "revoked", check.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, check.GetProperty("phone").ValueKind);
            var expected = outcome == "wrong_number" ? new[] { a.MemberId, b.MemberId } : [b.MemberId];
            Assert.Equal(expected, (await WorklistAsync(app.Client)).Select(Id));
            await AssertOtherUnchanged();
        }
        var before = await BusinessDigestAsync(app);
        Assert.Equal(0, (await SeedAsync(app, a, b)).Changed);
        Assert.Equal(before, await BusinessDigestAsync(app));
        Assert.Equal(b.MemberId, Id(Assert.Single(await WorklistAsync(app.Client))));
        await AssertOtherUnchanged();
        var own = await PostAsync(app.Client, "/outcomes/history", new { member_id = a.MemberId });
        Assert.Equal(2, own.GetProperty("items").GetArrayLength());
    }
}
