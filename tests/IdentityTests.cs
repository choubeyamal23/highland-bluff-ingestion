using System.Text.Json;
using Highland.Domain;
using Highland.Feeds;
using static Highland.Tests.MergeTests;

namespace Highland.Tests;

public sealed class IdentityTests
{
    private static readonly MemberFact Alias = Original with { MemberId = "TEST-B", FirstName = "Ex" };

    [Fact]
    public void Household_collisions_do_not_transfer_safety_or_claims()
    {
        var records = new RecordSet();
        records.Members.AddRange([Original, Alias with { LastName = "Other", Consent = Consent.Revoked }]);
        records.Claims.Add(Claim with { MemberId = Alias.MemberId });
        var members = Reconciliation.Build(Rules, records);
        Assert.Equal(2, members.Length);
        Assert.True(members[0].Listed);
        Assert.Equal(2, members[0].Score);
        Assert.False(members[1].Listed);
        Assert.Equal(1, members[1].Score);
    }

    [Fact]
    public void Ambiguity_is_local_and_reviewed_links_are_reversible_without_moving_source_history()
    {
        var records = new RecordSet();
        records.Members.AddRange([Alias, Original, Alias with { MemberId = "TEST-C" },
            Original with { MemberId = "TEST-D", BirthYear = 1970 }]);
        records.Claims.Add(Claim with { MemberId = Alias.MemberId });
        records.Outcomes.Add(new(Alias.MemberId, new(At, Disposition.WrongNumber), Alias.Phone));
        var ambiguous = Reconciliation.Build(Rules, records);
        Assert.Equal(4, ambiguous.Length);
        Assert.Equal(3, ambiguous.Count(m => m.Holds.Contains("ambiguous_identity")));
        Assert.Equal("TEST-D", Assert.Single(ambiguous, m => m.Listed).MemberId);

        var pair = Pair.Of(Alias.MemberId, Original.MemberId);
        records.Decisions[pair] = true;
        var resolved = Reconciliation.Build(Rules, records);
        Assert.Equal(3, resolved.Length);
        Assert.Equal(["TEST-A", "TEST-B"], resolved[0].Aliases);
        Assert.Equal(1, resolved[0].Score);
        Assert.True(resolved[0].WrongNumber);

        records.Decisions[pair] = false;
        records.Decisions[Pair.Of("TEST-A", "TEST-C")] = false;
        records.Decisions[Pair.Of("TEST-B", "TEST-C")] = false;
        records.Separations["TEST-A"] = Guid.NewGuid();
        var separated = Reconciliation.Build(Rules, records);
        Assert.Equal(4, separated.Length);
        Assert.Equal(2, separated[0].Score);
        Assert.False(separated[0].WrongNumber);
        Assert.Contains("safety_confirmation", separated[0].Holds);
        Assert.Equal(1, separated[1].Score);
        Assert.True(separated[1].WrongNumber);
    }

    [Fact]
    public async Task Supplied_exports_reconcile_independently_of_input_order()
    {
        var directory = AppContext.BaseDirectory;
        using var config = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "appsettings.json")));
        var policy = new Policy(config.RootElement.GetProperty("Policy").Deserialize<PolicyOptions>()!);
        var batch = await new FixtureFeed(Path.Combine(directory, "fixtures")).ReadAsync(CancellationToken.None);
        var input = new RecordSet();
        foreach (var e in batch.Facts)
        {
            if (e.Feed == HighlandExport.Members) input.Members.Add(JsonSerializer.Deserialize<MemberFact>(e.Body)!);
            else input.Claims.Add(JsonSerializer.Deserialize<ClaimFact>(e.Body)!);
        }
        var members = Reconciliation.Build(policy, input);
        Assert.Equal(112, members.Length);
        Assert.Equal(115, members.Sum(m => m.Aliases.Length));
        Assert.Equal(3, members.Count(m => m.Aliases.Length == 2));
        Assert.Equal(15, members.Count(m => m.Consent == Consent.Revoked));
        Assert.Equal(1, members.Count(m => m.Aliases.Length == 2 && m.Consent == Consent.Revoked
            && m.CareManager is null && m.ReviewReasons.Contains("base_routing_conflict")));
        Assert.Equal(2, members.Count(m => m.Consent != Consent.Revoked && m.Score == 0));
        Assert.Equal(4, members.Sum(m => m.Gaps.Evidence.Count(g => g.ClosedBy.Length > 0)));
        Assert.Equal(1, members.Count(m => m.Aliases.Length > 1 && m.Gaps.Evidence.Any(g => g.ClosedBy.Length > 0)));
        Assert.Equal(40, members.Count(m => m.Listed && m.Score == 2));
        Assert.Equal(55, members.Count(m => m.Listed && m.Score == 1));
        input.Members.Reverse();
        input.Claims.Reverse();
        Assert.Equal(Canonical.Fingerprint(members), Canonical.Fingerprint(Reconciliation.Build(policy, input)));
    }
}
