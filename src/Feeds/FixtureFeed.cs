using System.Text.Json;
using Highland.Domain;
using static Highland.Feeds.HighlandExport;

namespace Highland.Feeds;

public sealed record Evidence(string Feed, int Page, int Row, string MemberId, string Hash, string Body);
public sealed record Rejection(string Feed, int Page, int Row, string? MemberId, string Reason, byte[] Payload);
public sealed record Snapshot(DateOnly Date, int Pages, List<Evidence> Facts, List<Rejection> Rejections)
{
    public bool Incomplete => Rejections.Any(r => r.Row == 0);
}

public sealed class FixtureFeed(string directory)
{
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
        try
        {
            bytes = await File.ReadAllBytesAsync(Path.Combine(directory, "metadata.json"), ct);
            using var dictionary = Parse(bytes);
            CheckDictionary(dictionary.RootElement);
            feed = Members;
            for (page = 1; page <= pages; page++)
            {
                bytes = [];
                bytes = await File.ReadAllBytesAsync(Path.Combine(directory, $"members_page_{page}.json"), ct);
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
            bytes = await File.ReadAllBytesAsync(Path.Combine(directory, "recent_claims.json"), ct);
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
        return new(snapshot, pages, facts, rejections);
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
