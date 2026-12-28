using System.Net;
using System.Net.Http.Headers;

namespace Highland.Feeds;

public sealed class HttpExportTransport : IExportTransport
{
    private static readonly UpstreamBudget Shared = new(TimeProvider.System, Task.Delay);
    private readonly HttpClient client;
    private readonly UpstreamBudget budget;

    public HttpExportTransport(HttpClient client) : this(client, Shared) { }

    internal HttpExportTransport(HttpClient client, UpstreamBudget budget)
    {
        if (client.BaseAddress is not { Scheme: "https", UserInfo: "", Query: "", Fragment: "" })
            throw new ArgumentException("invalid_upstream_origin", nameof(client));
        this.client = client;
        this.budget = budget;
    }

    public async Task<byte[]> ReadAsync(string feed, int page, CancellationToken ct)
    {
        var path = feed switch
        {
            HighlandExport.Metadata => "/v1/metadata",
            HighlandExport.Members when page > 0 => $"/v1/members?page={page}",
            HighlandExport.MembersV2 when page > 0 => $"/v2/members?page={page}",
            HighlandExport.Claims => "/v1/claims/recent",
            _ => throw new InvalidFeed("unknown_resource")
        };
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var content = await budget.AttemptAsync(client, path, attempt, ct);
            if (content is not null)
                return content;
        }
        throw new InvalidFeed("upstream_retries_exhausted");
    }
}

internal sealed class UpstreamBudget(TimeProvider clock, Func<TimeSpan, CancellationToken, Task> delay)
{
    private static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(200);
    private readonly SemaphoreSlim gate = new(1, 1);
    private long? last;
    private TimeSpan interval;

    // Serialize starts and response feedback so no queued reader slips past a shared 429.
    public async Task<byte[]?> AttemptAsync(HttpClient client, string path, int attempt, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            while (last.HasValue)
            {
                var wait = interval - clock.GetElapsedTime(last.Value);
                if (wait <= TimeSpan.Zero)
                    break;
                // Leave the cooldown in place; never shorten a long vendor delay to fit our budget.
                if (wait > TimeSpan.FromSeconds(30))
                    throw new InvalidFeed("upstream_retry_deferred");
                await delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), ct);
            }

            ct.ThrowIfCancellationRequested();
            interval = Spacing;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            RetryConditionHeaderValue? retry = null;
            try
            {
                using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, timeout.Token);
                    return await response.Content.ReadAsByteArrayAsync(timeout.Token);
                }
                if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
                    throw new InvalidFeed("upstream_rejected");
                retry = response.Headers.RetryAfter;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested
                && (timeout.IsCancellationRequested || ex.InnerException is TimeoutException))
            {
                // A per-attempt timeout is transient; cancellation of the import itself must propagate.
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError
                or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded or HttpRequestError.Unknown)
            {
                // Back off on a transient transport interruption without retaining exception text.
            }
            catch (HttpRequestException)
            {
                throw new InvalidFeed("upstream_unavailable");
            }
            finally
            {
                last = clock.GetTimestamp();
            }

            var backoff = retry?.Delta ?? retry?.Date - clock.GetUtcNow()
                ?? TimeSpan.FromMilliseconds((250 << attempt) + Random.Shared.Next(0, 151));
            interval = backoff > Spacing ? backoff : Spacing;
            return null;
        }
        finally
        {
            gate.Release();
        }
    }
}
