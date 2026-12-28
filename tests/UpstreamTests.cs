using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Highland.Feeds;

namespace Highland.Tests;

internal sealed class UpstreamClock : TimeProvider
{
    private long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref ticks);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

    public async Task AdvanceAsync(TimeSpan delay, CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        Interlocked.Add(ref ticks, delay.Ticks);
    }
}

internal sealed class MockVendor(TimeProvider clock) : HttpMessageHandler
{
    public const string MiddlePage = "/v1/members?page=2";
    public static readonly string[] Resources =
        ["/v1/metadata", "/v1/members?page=1", MiddlePage, "/v1/members?page=3", "/v1/claims/recent"];
    public List<(string Path, DateTimeOffset At)> Calls { get; } = [];
    public Func<string, HttpResponseMessage?>? Intercept { get; set; }
    public HttpClient Client() => new(this, disposeHandler: false) { BaseAddress = new Uri("https://vendor.example") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Headers.Authorization);
        var path = request.RequestUri!.PathAndQuery;
        Calls.Add((path, clock.GetUtcNow()));
        var name = path switch
        {
            "/v1/metadata" => "metadata.json",
            "/v1/members?page=1" => "members_page_1.json",
            MiddlePage => "members_page_2.json",
            "/v1/members?page=3" => "members_page_3.json",
            "/v1/claims/recent" => "recent_claims.json",
            _ => throw new InvalidOperationException("unexpected_upstream_path")
        };
        if (Intercept?.Invoke(path) is { } response)
            return response;
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", name), ct);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    }
}

public sealed class UpstreamTests
{
    [Fact]
    public async Task Upstream_concurrent_readers_and_retries_observe_one_pacing_and_cooldown_budget()
    {
        var clock = new UpstreamClock();
        var budget = new UpstreamBudget(clock, clock.AdvanceAsync);
        using var vendor = new MockVendor(clock);
        using var a = vendor.Client();
        using var b = vendor.Client();
        vendor.Intercept = _ => vendor.Calls.Count == 1
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2)) }
            }
            : null;
        var feeds = new[] { a, b }.Select(c => new FixtureFeed(new HttpExportTransport(c, budget)));
        var batches = await Task.WhenAll(feeds.Select(f => f.ReadAsync(default)));
        Assert.All(batches, batch => Assert.Equal(123, batch.Facts.Count));
        Assert.Equal(11, vendor.Calls.Count);
        var times = vendor.Calls.Select(c => c.At).ToArray();
        Assert.True(times[1] - times[0] >= TimeSpan.FromSeconds(2));
        for (var i = 1; i < times.Length; i++)
        {
            Assert.True(times[i] - times[i - 1] >= TimeSpan.FromMilliseconds(200));
            if (i >= 5)
                Assert.True(times[i] - times[i - 5] >= TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData(401, 1, "upstream_rejected")]
    [InlineData(404, 1, "upstream_rejected")]
    [InlineData(429, 4, "upstream_retries_exhausted")]
    [InlineData(503, 4, "upstream_retries_exhausted")]
    public async Task Upstream_bounds_retries_and_never_persists_an_error_body(int code, int attempts, string reason)
    {
        var clock = new UpstreamClock();
        using var vendor = new MockVendor(clock)
        {
            Intercept = _ => new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("untrusted") }
        };
        using var client = vendor.Client();
        var feed = new FixtureFeed(new HttpExportTransport(client, new(clock, clock.AdvanceAsync)));
        var batch = await feed.ReadAsync(default);
        var issue = Assert.Single(batch.Rejections);
        Assert.Equal(reason, issue.Reason);
        Assert.Empty(issue.Payload);
        Assert.Equal(attempts, vendor.Calls.Count);
        for (var i = 1; i < attempts; i++)
        {
            var delay = vendor.Calls[i].At - vendor.Calls[i - 1].At;
            var minimum = 250 << (i - 1);
            Assert.InRange(delay.TotalMilliseconds, minimum, minimum + 150);
        }
    }

    [Fact]
    public async Task Upstream_long_retry_after_defers_instead_of_retrying_early()
    {
        var clock = new UpstreamClock();
        using var vendor = new MockVendor(clock)
        {
            Intercept = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5)) }
            }
        };
        using var client = vendor.Client();
        var feed = new FixtureFeed(new HttpExportTransport(client, new(clock, clock.AdvanceAsync)));
        for (var i = 0; i < 2; i++)
            Assert.Equal("upstream_retry_deferred", Assert.Single((await feed.ReadAsync(default)).Rejections).Reason);
        Assert.Single(vendor.Calls);
    }

    [Fact]
    public async Task Upstream_cancellation_during_backoff_stops_before_the_next_attempt()
    {
        var clock = new UpstreamClock();
        using var vendor = new MockVendor(clock) { Intercept = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };
        using var client = vendor.Client();
        using var cancel = new CancellationTokenSource();
        var budget = new UpstreamBudget(clock, (_, ct) =>
        {
            cancel.Cancel();
            return Task.FromCanceled(ct);
        });
        var feed = new FixtureFeed(new HttpExportTransport(client, budget));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => feed.ReadAsync(cancel.Token));
        Assert.Single(vendor.Calls);
    }
}

public sealed partial class ServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upstream_429_retries_the_same_middle_page_and_replays_without_business_changes(bool httpDate)
    {
        var clock = new UpstreamClock();
        using var vendor = new MockVendor(clock);
        using var client = vendor.Client();
        var source = new HttpExportTransport(client, new(clock, clock.AdvanceAsync));
        var deadline = clock.GetUtcNow().AddSeconds(5);
        vendor.Intercept = path => path == MockVendor.MiddlePage && vendor.Calls.Count == 3
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = httpDate ? new(deadline) : new(TimeSpan.FromSeconds(2)) }
            }
            : null;
        await using var app = await pg.CreateAsync(demo: true, operatorSource: source);
        await app.AuthorizeAsync();
        var first = await PostAsync(app.Client, "/ingest", new { version = "v1" });
        Assert.Equal(115, first.GetProperty("new_member_facts").GetInt32());
        Assert.Equal(8, first.GetProperty("new_claim_facts").GetInt32());
        Assert.Equal(112, first.GetProperty("changed").GetInt32());
        Assert.Equal(95, (await WorklistAsync(app.Client)).Count);
        var expected = MockVendor.Resources.ToList();
        expected.Insert(3, MockVendor.MiddlePage);
        Assert.Equal(expected, vendor.Calls.Select(c => c.Path));
        var due = httpDate ? deadline : vendor.Calls[2].At.AddSeconds(2);
        Assert.Equal(due, vendor.Calls[3].At);
        var baseline = await BusinessDigestAsync(app);
        var replay = await PostAsync(app.Client, "/ingest", new { version = "v1" });
        Assert.Equal(123, replay.GetProperty("duplicates").GetInt32());
        Assert.Equal(0, replay.GetProperty("changed").GetInt32());
        Assert.Equal(baseline, await BusinessDigestAsync(app));
        Assert.Equal(MockVendor.Resources, vendor.Calls.Skip(6).Select(c => c.Path));

        using var demo = await DemoAsync(app);
        var sandbox = await PostAsync(demo, "/ingest", new { });
        Assert.Equal(113, sandbox.GetProperty("changed").GetInt32());
        Assert.Equal(11, vendor.Calls.Count);
    }

    [Fact]
    public async Task Upstream_exhaustion_quarantines_the_page_then_clean_replay_recovers()
    {
        var clock = new UpstreamClock();
        using var vendor = new MockVendor(clock);
        using var client = vendor.Client();
        vendor.Intercept = path => path == MockVendor.MiddlePage ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;
        await using var app = await pg.CreateAsync(operatorSource: new HttpExportTransport(client, new(clock, clock.AdvanceAsync)));
        await app.AuthorizeAsync();
        using var response = await app.Client.PostAsJsonAsync("/ingest", new { version = "v1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(4, vendor.Calls.Count(c => c.Path == MockVendor.MiddlePage));
        var status = await app.Client.GetFromJsonAsync<JsonElement>("/admin/status");
        Assert.Equal("failed", status.GetProperty("runs")[0].GetProperty("status").GetString());
        Assert.Equal("upstream_retries_exhausted", status.GetProperty("last_error").GetProperty("code").GetString());
        Assert.Equal(1, status.GetProperty("quarantine").GetArrayLength());
        Assert.Equal(0, status.GetProperty("counts").GetProperty("golden").GetInt32());
        vendor.Intercept = null;
        await PostAsync(app.Client, "/ingest", new { version = "v1" });
        Assert.Equal(95, (await WorklistAsync(app.Client)).Count);
        Assert.Equal("[]", await app.Client.GetStringAsync("/admin/quarantine"));
    }
}
