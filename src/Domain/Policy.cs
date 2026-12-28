namespace Highland.Domain;

public sealed record PolicyOptions(
    int MeasureYear, Dictionary<string, string[]> QualifyingCodes, int CooldownHours, string[] NameFamilies);

public sealed class Policy
{
    private readonly Dictionary<string, string> codeToMeasure = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);

    public int Year { get; }
    public TimeSpan Cooldown { get; }
    public string ProjectionKey { get; }

    public Policy(PolicyOptions options)
    {
        if (options.MeasureYear is < 1900 or > 9999 || options.CooldownHours is < 0 or > 8760)
            throw new ArgumentException("invalid_policy_window");
        Year = options.MeasureYear;
        Cooldown = TimeSpan.FromHours(options.CooldownHours);

        if (options.QualifyingCodes.Count != 2)
            throw new ArgumentException("missing_measure_policy");
        foreach (var (measure, codes) in options.QualifyingCodes)
        {
            if (!Tracked(measure) || codes.Length == 0)
                throw new ArgumentException("invalid_measure_policy");
            foreach (var code in codes)
                if (Canonical.Id(code) != code || !codeToMeasure.TryAdd(code, measure))
                    throw new ArgumentException("invalid_or_overlapping_claim_code");
        }
        foreach (var family in options.NameFamilies)
        {
            var variants = family.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (variants.Length < 2 || variants.Any(v => !names.TryAdd(v, variants[0])))
                throw new ArgumentException("invalid_or_overlapping_name_family");
        }
        ProjectionKey = Canonical.Fingerprint(new
        {
            Year,
            Codes = codeToMeasure.OrderBy(p => p.Key, StringComparer.Ordinal),
            Names = names.OrderBy(p => p.Key, StringComparer.Ordinal)
        });
    }

    public static bool Tracked(string measure) => measure is "CBP" or "GSD";
    public string NameKey(string firstName) => names.GetValueOrDefault(firstName) ?? firstName.ToUpperInvariant();
    public string? Qualifies(ClaimFact claim) => claim.ServiceDate.Year == Year
        ? codeToMeasure.GetValueOrDefault(claim.Code) : null;
}
