namespace Highland.Domain;

public readonly record struct Pair(string Left, string Right)
{
    public static Pair Of(string a, string b) => string.CompareOrdinal(a, b) < 0 ? new(a, b) : new(b, a);
}

public sealed record IdentityGroup(string[] Aliases, string[] PossibleMatches);

public static class Identity
{
    public static string? ComparisonKey(Policy policy, string? first, string? last, int? year, string? phone)
    {
        if (first is null || last is null || year is null || Canonical.Phone(phone) is not { } digits)
            return null;
        return Canonical.Fingerprint(new { Family = policy.NameKey(first), Surname = last.ToUpperInvariant(), year, digits });
    }

    public static IEnumerable<IdentityGroup> Resolve(Policy policy, IEnumerable<MemberFact> facts,
        IReadOnlyDictionary<Pair, bool> decisions)
    {
        var profiles = facts.GroupBy(f => f.MemberId)
            .ToDictionary(g => g.Key, g => new MemberMerge(g), StringComparer.Ordinal);
        // A family/phone collision is not a link. Only use a complete comparison key.
        foreach (var bucket in profiles.Keys.GroupBy(id => profiles[id].Identity(policy)))
        {
            var ids = bucket.Order(StringComparer.Ordinal).ToArray();
            if (bucket.Key is null || ids.Length == 1)
            {
                foreach (var id in ids)
                    yield return new([id], []);
                continue;
            }

            var selected = new HashSet<string>(StringComparer.Ordinal);
            var groups = new List<string[]>();
            foreach (var pair in decisions.Where(d => d.Value).Select(d => d.Key))
            {
                if (!ids.Contains(pair.Left) || !ids.Contains(pair.Right) || !Compatible(pair.Left, pair.Right))
                    continue;
                if (!selected.Add(pair.Left) || !selected.Add(pair.Right))
                    throw new InvalidOperationException("overlapping_identity_decisions");
                groups.Add([pair.Left, pair.Right]);
            }

            // An approved link is one candidate, not evidence that every other match is unrelated.
            groups.AddRange(ids.Where(id => !selected.Contains(id)).Select(id => new[] { id }));
            var candidates = groups.ToDictionary(group => group, group => groups.Where(other => group != other
                && !group.Any(a => other.Any(b => decisions.TryGetValue(Pair.Of(a, b), out var linked) && !linked)))
                .ToArray());
            foreach (var group in groups)
            {
                var matches = candidates[group];
                if (group.Length == 1 && matches is [[var match]] && candidates[matches[0]].Length == 1
                    && Compatible(group[0], match))
                {
                    if (string.CompareOrdinal(group[0], match) < 0)
                        yield return new([group[0], match], []);
                }
                else
                    yield return new(group, matches.SelectMany(m => m).Order(StringComparer.Ordinal).ToArray());
            }
        }

        bool Compatible(string a, string b) => profiles[a].Sex is null || profiles[b].Sex is null
            || profiles[a].Sex == profiles[b].Sex;
    }
}
