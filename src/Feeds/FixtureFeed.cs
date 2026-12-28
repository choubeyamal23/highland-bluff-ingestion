using System.Security.Cryptography;
using System.Text.Json;
using Highland.Domain;
using static Highland.Feeds.HighlandExport;

namespace Highland.Feeds;

public enum ExportMode { V1, V2, Both }

public sealed record Cutover(bool V1Enabled, bool Paused)
{
    public ExportMode Default => V1Enabled ? ExportMode.Both : ExportMode.V2;
    public const string RetirementUtc = "2026-12-28T00:00:00Z";
}

public sealed record Evidence(string Feed, int Page, int Row, string MemberId, string Hash, string Body,
    int SchemaVersion = 1);
public sealed record Rejection(string Feed, int Page, int Row, string? MemberId, string Reason, byte[] Payload,
    DateTimeOffset? EffectiveAt = null);
public sealed record Snapshot(DateOnly Date, int Pages, List<Evidence> Facts, List<Rejection> Rejections,
    string? BundleDigest = null, ExportMode Mode = ExportMode.V1)
{
    public bool Incomplete => Rejections.Any(r => BlocksPublication(r, Mode));
    // The shared v1 dictionary is advisory for v2's independently versioned envelope.
    internal static bool BlocksPublication(Rejection issue, ExportMode mode) =>
        issue.Row == 0 && !(mode == ExportMode.V2 && issue.Feed == Metadata);
    public bool PublicFixture => !Incomplete && BundleDigest == (Mode switch
    {
        ExportMode.V1 => "2F2C4D97E0548D2A63BB471975B0AF53B7B87FBB5123E3DFBEA258E63987A3A4",
        ExportMode.V2 => "15C5F18A2D8DA619EE0E21AC1F212F9FA15F4CB7E48C906E86FDB9CB83B6C563",
        ExportMode.Both => "51F6F44D98069531C047E8E6503434EED4EA8AD8B83E9BA1C3130C124F53E278",
        _ => throw new InvalidFeed("unsupported_export")
    });
}

public interface IExportTransport
{
    Task<byte[]> ReadAsync(string feed, int page, CancellationToken ct);
}

internal sealed class FileExportTransport(string directory) : IExportTransport
{
    public Task<byte[]> ReadAsync(string feed, int page, CancellationToken ct)
    {
        var name = feed switch
        {
            Metadata => "metadata.json",
            Members when page > 0 => $"members_page_{page}.json",
            MembersV2 when page == 1 => "members_v2_overlap.json",
            Claims => "recent_claims.json",
            _ => throw new InvalidFeed("unknown_resource")
        };
        return File.ReadAllBytesAsync(Path.Combine(directory, name), ct);
    }
}

public sealed class FixtureFeed(IExportTransport transport)
{
    public FixtureFeed(string directory) : this(new FileExportTransport(directory)) { }

    private const int MaxPages = 10_000;

    public async Task<Snapshot> ReadAsync(CancellationToken ct, ExportMode mode = ExportMode.V1)
    {
        List<Evidence> facts = [];
        List<Rejection> rejections = [];
        var pages = 1;
        DateOnly snapshot = default;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await ReadChainAsync(Metadata);
        if (mode != ExportMode.V1)
            await ReadChainAsync(MembersV2);
        if (!rejections.Any(r => Snapshot.BlocksPublication(r, mode)))
            await ReadChainAsync(Claims);
        var bundle = transport is FileExportTransport ? Convert.ToHexString(digest.GetHashAndReset()) : null;
        return new(snapshot, pages, facts, rejections, bundle, mode);

        async Task ReadChainAsync(string feed)
        {
            var page = feed == Metadata ? 0 : 1;
            var total = 1;
            byte[] bytes = [];
            try
            {
                for (; page <= total; page++)
                {
                    bytes = [];
                    bytes = await transport.ReadAsync(feed, page, ct);
                    digest.AppendData(bytes);
                    using var document = Parse(bytes);
                    var root = document.RootElement;
                    if (feed is Metadata or Claims && root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("data", out var misplaced) && misplaced.ValueKind == JsonValueKind.Array
                        && misplaced.EnumerateArray().Any(IsMemberRow))
                    {
                        var index = 0;
                        foreach (var row in misplaced.EnumerateArray())
                        {
                            index++;
                            if (!IsMemberRow(row)) continue;
                            var v2 = row.TryGetProperty("consent", out _) || row.TryGetProperty("member_id", out _);
                            if (MemberId(row, v2 ? "member_id" : "mbr_id") is null)
                                rejections.Add(new(v2 ? MembersV2 : Members, page, index, null,
                                    "unidentified_member", JsonSerializer.SerializeToUtf8Bytes(row)));
                        }
                        throw new InvalidFeed("misrouted_members");
                    }
                    if (feed == Metadata)
                    {
                        CheckDictionary(root);
                        if (mode == ExportMode.V2)
                            return;
                        feed = Members;
                        continue;
                    }
                    var data = Data(root);
                    if (feed != Claims)
                    {
                        var v2 = feed == MembersV2;
                        if (page == 1)
                        {
                            total = Number(root, "total_pages") ?? 0;
                            if (!v2)
                                snapshot = Date(root, "snapshot_date");
                            if (!v2 || mode == ExportMode.V2)
                                pages = total;
                        }
                        var next = page < total ? $"/{(v2 ? "v2" : "v1")}/members?page={page + 1}" : null;
                        var size = Number(root, "page_size") ?? (v2 ? PageSize : 0);
                        var version = Number(root, "schema_version");
                        if (v2 ? version != 2 : version is not (null or 1))
                            throw new InvalidFeed("unsupported_schema_version");
                        if (total is < 1 or > MaxPages || Number(root, "page") != page || size != PageSize
                            || Number(root, "total_pages") != total || !v2 && Date(root, "snapshot_date") != snapshot
                            || Text(root, "next_page") != next || data.GetArrayLength() is 0 or > PageSize
                            || page < total && data.GetArrayLength() != PageSize)
                            throw new InvalidFeed("page_discontinuity");
                    }
                    ReadRows(data, page, feed, snapshot, facts, rejections);
                }
            }
            catch (Exception ex) when (ex is InvalidFeed or IOException or UnauthorizedAccessException or JsonException)
            {
                var reason = ex switch
                {
                    InvalidFeed issue => issue.Message,
                    JsonException => "invalid_json",
                    _ => "feed_unavailable"
                };
                rejections.Add(new(feed, page, 0, null, reason, bytes));
            }
        }
    }

    private static bool IsMemberRow(JsonElement row) => row.ValueKind == JsonValueKind.Object &&
        (row.TryGetProperty("outreach_consent", out _) || row.TryGetProperty("enrollment_status", out _)
        || row.TryGetProperty("consent", out _) || row.TryGetProperty("member_id", out _) && row.TryGetProperty("status", out _));

    private static JsonDocument Parse(byte[] bytes) =>
        JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });

    private static JsonElement Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array ? data : throw new InvalidFeed("invalid_envelope");

    private static void ReadRows(JsonElement data, int page, string feed, DateOnly snapshot,
        List<Evidence> facts, List<Rejection> rejections)
    {
        var position = 0;
        foreach (var row in data.EnumerateArray())
        {
            position++;
            var id = MemberId(row, feed == MembersV2 ? "member_id" : "mbr_id");
            try
            {
                object fact = feed switch
                {
                    Members => Member(row, snapshot),
                    MembersV2 => CorvanaV2.Member(row),
                    Claims => Claim(row),
                    _ => throw new InvalidFeed("unknown_resource")
                };
                // Transport version is provenance, not a new identity or idempotency namespace.
                facts.Add(new(feed == MembersV2 ? Members : feed, page, position, id!, Canonical.Fingerprint(fact),
                    JsonSerializer.Serialize(fact), feed == MembersV2 ? 2 : 1));
            }
            catch (InvalidFeed failure)
            {
                rejections.Add(new(feed, page, position, id, failure.Message,
                    JsonSerializer.SerializeToUtf8Bytes(row), feed == MembersV2 ? CorvanaV2.SourceTime(row) : null));
            }
        }
    }
}
