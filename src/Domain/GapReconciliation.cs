namespace Highland.Domain;

public sealed record GapEvidence(string Measure, string[] OpenedBy, string[] ClosedBy);
public sealed record GapResult(GapEvidence[] Evidence, bool ClaimConflict, bool UnmappedGap)
{
    public string[] Open => Evidence.Where(g => g.ClosedBy.Length == 0).Select(g => g.Measure).ToArray();
}

public static class GapReconciliation
{
    public static GapResult Evaluate(Policy policy, IEnumerable<MemberFact> facts, IEnumerable<ClaimFact> claims)
    {
        var openings = facts.Where(f => f.Snapshot.Year == policy.Year)
            .SelectMany(f => f.Gaps.Select(g => (Measure: g, Hash: Canonical.Fingerprint(f))))
            .ToLookup(g => g.Measure, g => g.Hash);
        var events = claims.Distinct().ToArray();
        var byId = events.Where(c => c.ClaimId is not null).ToLookup(c => c.ClaimId!);
        var conflicts = byId.Any(g => g.Count() > 1);
        var reversed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var reversal in events.Where(c => c.ReversesClaimId is not null))
        {
            var originals = byId[reversal.ReversesClaimId!].ToArray();
            if (originals.Length != 1 || originals[0].ReversesClaimId is not null
                || originals[0].Code != reversal.Code || originals[0].ServiceDate != reversal.ServiceDate)
            {
                conflicts = true;
                continue;
            }
            reversed.Add(reversal.ReversesClaimId!);
        }

        var closures = events.Where(c => c.ReversesClaimId is null
                && (c.ClaimId is null || !reversed.Contains(c.ClaimId) && byId[c.ClaimId].Count() == 1))
            .ToLookup(policy.Qualifies, Canonical.Fingerprint);
        var evidence = openings.Where(g => Policy.Tracked(g.Key)).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new GapEvidence(g.Key, Sorted(g), Sorted(closures[g.Key]))).ToArray();
        return new(evidence, conflicts, openings.Any(g => !Policy.Tracked(g.Key)));
    }

    private static string[] Sorted(IEnumerable<string> values) =>
        values.Distinct().Order(StringComparer.Ordinal).ToArray();
}
