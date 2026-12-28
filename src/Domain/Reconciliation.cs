namespace Highland.Domain;

// One tenant's immutable evidence and the decisions applicable to this projection.
public sealed class RecordSet
{
    public List<MemberFact> Members { get; } = [];
    public List<ClaimFact> Claims { get; } = [];
    public List<OutcomeFact> Outcomes { get; } = [];
    public List<PhoneStop> PhoneStops { get; } = [];
    public Dictionary<Pair, bool> Decisions { get; } = [];
    public Dictionary<string, Guid> Separations { get; } = [];
    public HashSet<string> Confirmations { get; } = [];
    public HashSet<string> HeldAliases { get; } = [];
    public HashSet<string> UnverifiedStops { get; } = [];
    public bool MemberFeedHold { get; set; }
    public bool ClaimsFeedHold { get; set; }
}

public static class Reconciliation
{
    public static MemberState[] Build(Policy policy, RecordSet data, IEnumerable<IdentityGroup>? groups = null)
    {
        var members = data.Members.ToLookup(f => f.MemberId);
        var claims = data.Claims.ToLookup(f => f.MemberId);
        var outcomes = data.Outcomes.ToLookup(f => f.MemberId);
        var stops = data.PhoneStops.ToLookup(f => f.MemberId);
        var conflicts = data.Claims.Where(c => c.ClaimId is not null).Distinct()
            .GroupBy(c => c.ClaimId).Where(g => g.Count() > 1)
            .SelectMany(g => g.Select(c => c.MemberId)).ToHashSet();
        var people = groups ?? Identity.Resolve(policy, data.Members, data.Decisions);
        return people.Select(Resolve).OrderBy(s => s.MemberId, StringComparer.Ordinal).ToArray();

        MemberState Resolve(IdentityGroup group)
        {
            var aliases = group.Aliases;
            var facts = new MemberMerge(aliases.SelectMany(a => members[a]));
            var evidence = aliases.SelectMany(a => claims[a]).ToArray();
            var history = aliases.SelectMany(a => outcomes[a]);
            var separations = aliases.Where(data.Separations.ContainsKey)
                .Select(a => data.Separations[a].ToString()).ToArray();
            List<string> holds = [];
            if (data.MemberFeedHold) holds.Add("member_feed_hold");
            if (data.ClaimsFeedHold && evidence.Length > 0) holds.Add("claims_feed_hold");
            if (aliases.Any(data.HeldAliases.Contains)) holds.Add("quarantine");
            if (data.UnverifiedStops.Count > 0 && facts.Identity(policy) is { } key && data.UnverifiedStops.Contains(key))
                holds.Add("unverified_alias_stop");
            if (aliases.Any(conflicts.Contains)) holds.Add("claim_conflict");
            return facts.Resolve(policy, evidence, history, group.PossibleMatches, holds,
                data.Confirmations, separations, aliases.SelectMany(a => stops[a]).ToArray());
        }
    }
}
