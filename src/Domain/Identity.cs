namespace Highland.Domain;

public readonly record struct Pair(string Left, string Right)
{
    public static Pair Of(string a, string b) => string.CompareOrdinal(a, b) < 0 ? new(a, b) : new(b, a);
}

public sealed record IdentityGroup(string[] Aliases, string[] PossibleMatches);

public static class Identity
{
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
            foreach (var pair in decisions.Where(d => d.Value).Select(d => d.Key))
            {
                if (!ids.Contains(pair.Left) || !ids.Contains(pair.Right) || !Compatible(pair.Left, pair.Right))
                    continue;
                if (!selected.Add(pair.Left) || !selected.Add(pair.Right))
                    throw new InvalidOperationException("overlapping_identity_decisions");
                yield return new([pair.Left, pair.Right], []);
            }

            var remaining = ids.Where(id => !selected.Contains(id)).ToArray();
            var candidates = remaining.ToDictionary(id => id, id => remaining.Where(other => id != other
                && (!decisions.TryGetValue(Pair.Of(id, other), out var linked) || linked)).ToArray());
            foreach (var id in remaining)
            {
                var matches = candidates[id];
                if (matches.Length == 1 && candidates[matches[0]].Length == 1 && Compatible(id, matches[0]))
                {
                    if (string.CompareOrdinal(id, matches[0]) < 0)
                        yield return new([id, matches[0]], []);
                }
                else
                    yield return new([id], matches);
            }
        }

        bool Compatible(string a, string b) => profiles[a].Sex is null || profiles[b].Sex is null
            || profiles[a].Sex == profiles[b].Sex;
    }
}
