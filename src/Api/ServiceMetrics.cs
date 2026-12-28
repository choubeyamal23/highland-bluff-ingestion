using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Highland.Storage;

namespace Highland.Api;

public sealed class ServiceMetrics
{
    private readonly ConcurrentDictionary<(string Tenant, string Operation), Timings> timings = new();

    public void Forget(List<string> expired)
    {
        foreach (var key in timings.Keys)
            if (expired.Contains(key.Tenant))
                timings.TryRemove(key, out _);
    }

    public void Record(HttpContext context, long started)
    {
        if (context.Items[typeof(TenantSession)] is not TenantSession session)
            return;
        // Use only known route templates, never request paths, query strings or caller-provided labels.
        var name = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText switch
        {
            "/ingest" => "ingest",
            "/members/lookup" => "lookup",
            "/members/search" => "search",
            "/worklist" => "worklist",
            "/precontact" => "precontact",
            "/outcomes" => "outcome",
            _ => null
        };
        if (name is null)
            return;
        var elapsed = Stopwatch.GetElapsedTime(started);
        var success = !context.RequestAborted.IsCancellationRequested && context.Response.StatusCode is >= 200 and < 300;
        timings.GetOrAdd((session.Caller.Tenant, name), _ => new Timings()).Record(elapsed, success);
    }

    public async Task<IResult> RenderAsync(TenantSession session, CancellationToken ct)
    {
        var caller = session.Caller;
        using var status = JsonDocument.Parse(await Status.ReadAsync(session, ct));
        var root = status.RootElement;
        var counts = root.GetProperty("counts");
        var buffer = new StringBuilder();
        foreach (var name in new[] { "golden", "listed", "held", "outcomes", "claim_facts", "member_facts", "needing_review" })
            buffer.AppendLine($"highland_{name} {counts.GetProperty(name).GetInt64()}");
        foreach (var version in new[] { "v1", "v2" })
            buffer.AppendLine($"highland_member_facts_by_version{{version=\"{version}\"}} {counts.GetProperty(version + "_member_facts").GetInt64()}");
        var rejected = root.GetProperty("quarantine").EnumerateArray().Sum(i => i.GetProperty("records").GetInt64());
        buffer.AppendLine($"highland_active_dead_letters {rejected}");
        buffer.AppendLine($"highland_ingest_runs_total {root.GetProperty("run_count").GetInt64()}");
        if (root.GetProperty("latest_full_snapshot").GetString() is { } date)
        {
            var source = DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var age = DateTime.UtcNow - source.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            buffer.AppendLine(FormattableString.Invariant($"highland_source_age_seconds {age.TotalSeconds:F0}"));
        }
        var runs = root.GetProperty("runs");
        if (runs.GetArrayLength() > 0 && runs[0].GetProperty("finished_at").ValueKind == JsonValueKind.String)
        {
            var duration = runs[0].GetProperty("finished_at").GetDateTimeOffset() - runs[0].GetProperty("started_at").GetDateTimeOffset();
            buffer.AppendLine(FormattableString.Invariant($"highland_last_ingest_transaction_seconds {duration.TotalSeconds:F6}"));
        }
        buffer.AppendLine("# TYPE highland_request_duration_seconds histogram");
        foreach (var ((tenant, operation), observations) in timings)
            if (tenant == caller.Tenant)
                observations.Append(buffer, operation);
        return Results.Text(buffer.ToString(), "text/plain; version=0.0.4");
    }

    private sealed class Timings
    {
        private static readonly int[] LimitsMs = [10, 50, 100, 200, 500, 1000];
        private readonly long[] buckets = new long[LimitsMs.Length];
        private long count, errors;
        private double total;

        public void Record(TimeSpan elapsed, bool success)
        {
            lock (buckets)
            {
                if (!success)
                {
                    errors++;
                    return;
                }
                count++;
                total += elapsed.TotalSeconds;
                for (var i = 0; i < LimitsMs.Length; i++)
                    if (elapsed.TotalMilliseconds <= LimitsMs[i])
                        buckets[i]++;
            }
        }

        public void Append(StringBuilder buffer, string operation)
        {
            var label = $"operation=\"{operation}\"";
            const string metric = "highland_request_duration_seconds";
            lock (buckets)
            {
                for (var i = 0; i < LimitsMs.Length; i++)
                    buffer.AppendLine(FormattableString.Invariant(
                        $"{metric}_bucket{{{label},le=\"{LimitsMs[i] / 1000d}\"}} {buckets[i]}"));
                buffer.AppendLine($"{metric}_bucket{{{label},le=\"+Inf\"}} {count}");
                buffer.AppendLine($"{metric}_count{{{label}}} {count}");
                buffer.AppendLine(FormattableString.Invariant($"{metric}_sum{{{label}}} {total:F6}"));
                buffer.AppendLine($"highland_request_failures_total{{{label}}} {errors}");
            }
        }
    }
}
