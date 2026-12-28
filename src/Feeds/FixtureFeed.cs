using System.Security.Cryptography;
using System.Text.Json;
using Highland.Domain;
using static Highland.Feeds.HighlandExport;

namespace Highland.Feeds;

public sealed record Evidence(string Feed, int Page, int Row, string MemberId, string Hash, string Body);
public sealed record Rejection(string Feed, int Page, int Row, string? MemberId, string Reason, byte[] Payload);
public sealed record Snapshot(DateOnly Date, int Pages, List<Evidence> Facts, List<Rejection> Rejections,
    string? BundleDigest = null)
{
    public bool Incomplete => Rejections.Any(r => r.Row == 0);
    // Only the byte-exact public export is eligible for unauthenticated sandbox provisioning.
    public bool PublicFixture => BundleDigest == "2F2C4D97E0548D2A63BB471975B0AF53B7B87FBB5123E3DFBEA258E63987A3A4";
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

    public async Task<Snapshot> ReadAsync(CancellationToken ct)
    {
        List<Evidence> facts = [];
        List<Rejection> rejections = [];
        var pages = 1;
        DateOnly snapshot = default;
        var feed = Metadata;
        var page = 0;
        byte[] bytes = [];
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        async Task<byte[]> ReadResourceAsync()
        {
            var content = await transport.ReadAsync(feed, page, ct);
            digest.AppendData(content);
            return content;
        }
        try
        {
            bytes = await ReadResourceAsync();
            using var dictionary = Parse(bytes);
            CheckDictionary(dictionary.RootElement);
            feed = Members;
            for (page = 1; page <= pages; page++)
            {
                bytes = [];
                bytes = await ReadResourceAsync();
                using var document = Parse(bytes);
                var root = document.RootElement;
                var data = Data(root);
                if (page == 1)
                {
                    snapshot = Date(root, "snapshot_date");
                    pages = Number(root, "total_pages") ?? 0;
                }
                var next = page < pages ? $"/v1/members?page={page + 1}" : null;
                if (pages is < 1 or > MaxPages || Number(root, "page") != page
                    || Number(root, "page_size") != PageSize || Number(root, "total_pages") != pages
                    || Date(root, "snapshot_date") != snapshot || Text(root, "next_page") != next
                    || data.GetArrayLength() is 0 or > PageSize || page < pages && data.GetArrayLength() != PageSize)
                    throw new InvalidFeed("page_discontinuity");
                ReadRows(data, page, feed, snapshot, facts, rejections);
            }
            feed = Claims;
            page = 1;
            bytes = [];
            bytes = await ReadResourceAsync();
            using var claims = Parse(bytes);
            ReadRows(Data(claims.RootElement), page, feed, snapshot, facts, rejections);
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
        var bundle = transport is FileExportTransport ? Convert.ToHexString(digest.GetHashAndReset()) : null;
        return new(snapshot, pages, facts, rejections, bundle);
    }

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
            try
            {
                object fact = feed == Members ? Member(row, snapshot) : Claim(row);
                facts.Add(new(feed, page, position, MemberId(row)!, Canonical.Fingerprint(fact),
                    JsonSerializer.Serialize(fact)));
            }
            catch (InvalidFeed failure)
            {
                rejections.Add(new(feed, page, position, MemberId(row), failure.Message,
                    JsonSerializer.SerializeToUtf8Bytes(row)));
            }
        }
    }
}
