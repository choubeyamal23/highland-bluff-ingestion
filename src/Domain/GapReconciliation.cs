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
        var observations = facts.Where(f => f.Snapshot.Year == policy.Year)
            .SelectMany(f => f.Gaps.Select(g => (Measure: g, Open: true, Fact: f))
                .Concat((f.ClosedGaps ?? []).Select(g => (Measure: g, Open: false, Fact: f))))
            .ToLookup(g => g.Measure);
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
            .ToLookup(policy.Qualifies);
        var evidence = new List<GapEvidence>();
        foreach (var group in observations.Where(g => Policy.Tracked(g.Key)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var openings = group.Where(o => o.Open).Select(o => o.Fact).ToArray();
            var lastOpen = openings.Select(f => f.EffectiveAt).DefaultIfEmpty().Max();
            var explicitClosures = group.Where(o => !o.Open && o.Fact.EffectiveAt >= lastOpen)
                .Select(o => Canonical.Fingerprint(o.Fact));
            // Claims have day precision only; a same-day qualifying service wins a tie.
            var qualified = closures[group.Key].Where(c => c.ServiceDate >= DateOnly.FromDateTime(lastOpen.UtcDateTime))
                .Select(Canonical.Fingerprint);
            evidence.Add(new(group.Key, Sorted(openings.Select(Canonical.Fingerprint)), Sorted(explicitClosures.Concat(qualified))));
        }
        return new([.. evidence], conflicts, observations.Any(g => !Policy.Tracked(g.Key)));
    }

    private static string[] Sorted(IEnumerable<string> values) =>
        values.Distinct().Order(StringComparer.Ordinal).ToArray();
}
