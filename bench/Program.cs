using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Highland;
using Highland.Domain;
using Highland.Tests;
using Microsoft.Extensions.DependencyInjection;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 1 || !int.TryParse(args[0], out var size) || size is not (52_000 or 5_000_000))
{
    Console.Error.WriteLine("Specify 52000 or 5000000. Only a new local Docker database is used.");
    return 2;
}

var drive = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory)!);
const long GiB = 1L << 30;
if (size == 5_000_000 && drive.AvailableFreeSpace < 35 * GiB)
    throw new InvalidOperationException("Large run requires at least 35 GiB free.");
var managers = size == 52_000 ? 6 : 120;
var cluster = new Postgres();
try
{
    await cluster.StartClusterAsync(["--cpus", "6", "--memory", "10g"],
        ["-c", "max_connections=140", "-c", "shared_buffers=512MB"]);
    await using var service = await cluster.CreateAsync();
    Console.WriteLine($"rows={size} managers={managers} clients=100 runtime={Environment.Version}");
    await SeedAsync(service);
    await service.AuthorizeAsync();
    var warmup = await RunAsync(service.Client, 5, managers, size, "warmup");
    var measured = await RunAsync(service.Client, 30, managers, size, "measured");
    return warmup && measured ? 0 : 1;
}
finally
{
    await cluster.DisposeAsync();
}

async Task SeedAsync(TestService service)
{
    var policy = service.Services.GetRequiredService<Policy>();
    var date = new DateOnly(policy.Year, 1, 1);
    var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
    var template = new MemberFact("SAMPLE", date, at, "Example", "Synthetic", "X", 1980, "2025550100",
        "en", "unit", 1, ["CBP"], new(at, Disposition.NoAnswer), Consent.Granted, Enrollment.Active);
    MemberFact[] variants =
    [
        template with { Gaps = ["CBP", "GSD"] }, template, template with { Consent = Consent.Unknown },
        template with { Consent = Consent.Revoked }, template with { Enrollment = Enrollment.Deceased },
        template with { Gaps = [] }
    ];
    var templates = JsonSerializer.Serialize(variants.Select((fact, bucket) =>
    {
        var data = new RecordSet();
        data.Members.Add(fact);
        var state = Reconciliation.Build(policy, data).Single();
        return new { bucket, state, card = state.Card, score = state.Score, listed = state.Listed, consent = state.Consent.ToString(),
            enrollment = state.Enrollment.ToString(), reviews = state.ReviewReasons, phone = state.Phone };
    }));
    var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Seed.sql"));
    var timer = Stopwatch.StartNew();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
    await using var connection = await service.Source.OpenConnectionAsync(timeout.Token);
    const int batch = 50_000;
    for (var lo = 1; lo <= size; lo += batch)
    {
        var hi = Math.Min(lo + batch - 1, size);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 90;
        command.Parameters.AddWithValue("lo", lo);
        command.Parameters.AddWithValue("hi", hi);
        command.Parameters.AddWithValue("managers", managers);
        command.Parameters.AddWithValue("tenant", Access.Tenant);
        command.Parameters.AddWithValue("year", policy.Year);
        command.Parameters.AddWithValue("templates", templates);
        await command.ExecuteNonQueryAsync(timeout.Token);
        await using var stats = connection.CreateCommand();
        stats.CommandText = "SELECT pg_database_size(current_database())";
        var bytes = (long)(await stats.ExecuteScalarAsync(timeout.Token))!;
        if (bytes > 24 * GiB || size == 5_000_000 && drive.AvailableFreeSpace < 20 * GiB)
            throw new InvalidOperationException("Benchmark disk budget reached.");
        if (hi % 500_000 == 0 || hi == size)
            Console.WriteLine($"seeded={hi} db_gib={(double)bytes / GiB:F2} seed_seconds={timer.Elapsed.TotalSeconds:F1}");
    }
    await using var verify = connection.CreateCommand();
    verify.CommandTimeout = 120;
    verify.CommandText = """
        ANALYZE members; ANALYZE aliases; ANALYZE member_versions; ANALYZE coverage;
        SELECT count(*) FROM members WHERE tenant = @tenant AND measure_year = @year
        """;
    verify.Parameters.AddWithValue("tenant", Access.Tenant);
    verify.Parameters.AddWithValue("year", policy.Year);
    if ((long)(await verify.ExecuteScalarAsync(timeout.Token))! != size)
        throw new InvalidOperationException("Incomplete benchmark seed.");
}

static async Task<bool> RunAsync(HttpClient client, int seconds, int managers, int rows, string phase)
{
    string[] routes = ["/members/lookup", "/worklist", "/precontact", "first", "after_score_2", "after_score_1", "sparse", "empty"];
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var clock = new Stopwatch();
    var tasks = Enumerable.Range(0, 100).Select(Worker).ToArray();
    clock.Start();
    gate.SetResult();
    var runs = await Task.WhenAll(tasks);
    clock.Stop();
    var success = true;
    var completed = 0;
    for (var operation = 0; operation < routes.Length; operation++)
    {
        var timings = runs.SelectMany(run => run[operation].Times).Order().ToArray();
        var failures = runs.Sum(run => run[operation].Failures);
        var p95 = timings.Length == 0 ? double.NaN : timings[(int)Math.Ceiling(0.95 * timings.Length) - 1];
        var passed = failures == 0 && timings.Length > 0 && p95 < 200;
        var gateResult = phase == "warmup" ? "not_scored" : passed ? "pass" : "fail";
        Console.WriteLine($"{phase} route={routes[operation]} successes={timings.Length} failures={failures} p95_ms={p95:F2} gate={gateResult}");
        if (operation < 3)
            completed += timings.Length;
        success &= phase == "warmup" ? failures == 0 : passed;
    }
    Console.WriteLine($"{phase} seconds={clock.Elapsed.TotalSeconds:F2} successful_rps={completed / clock.Elapsed.TotalSeconds:F1}");
    return success;

    async Task<Sample[]> Worker(int index)
    {
        var samples = routes.Select(_ => new Sample()).ToArray();
        var random = new Random(7919 + index);
        var round = index;
        await gate.Task;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            var operation = round++ % 3;
            var id = $"LOAD-{random.Next(1, rows + 1):D7}";
            var manager = random.Next(managers);
            var scenario = random.Next(10) switch { < 3 => 3, < 6 => 4, < 8 => 5, 8 => 6, _ => 7 };
            var managerName = scenario switch { 6 => "sparse", 7 => "empty", _ => $"unit-{manager}" };
            var expected = scenario switch { 6 => 1, 7 => 0, _ => 50 };
            var score = scenario == 5 ? 1 : 2;
            var cursor = random.Next(rows / 4, 3 * rows / 4) / managers * managers + manager;
            while (score == 2 ? cursor % 101 >= 36 : cursor % 101 is < 36 or >= 85)
                cursor += managers;
            object body = operation == 1
                ? new { care_manager = managerName, limit = 50,
                    after = scenario is 4 or 5 ? new { score, member_id = $"LOAD-{cursor:D7}" } : null }
                : new { member_id = id };

            void Record(double? elapsed)
            {
                samples[operation].Record(elapsed);
                if (operation == 1)
                    samples[scenario].Record(elapsed);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await client.PostAsJsonAsync(routes[operation], body, timeout.Token);
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (!response.IsSuccessStatusCode)
                {
                    Record(null);
                    continue;
                }
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
                var result = doc.RootElement;
                bool valid = operation switch
                {
                    0 => result.GetProperty("member_id").GetString() == id,
                    1 => result.GetProperty("items").GetArrayLength() == expected
                        && result.GetProperty("items").EnumerateArray().All(m =>
                            m.GetProperty("care_manager").GetString() == managerName),
                    _ => result.GetProperty("allowed").ValueKind is JsonValueKind.True or JsonValueKind.False
                };
                Record(valid ? elapsed : null);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
            {
                Record(null);
            }
        }
        return samples;
    }
}

sealed class Sample
{
    public List<double> Times { get; } = [];
    public int Failures { get; private set; }
    public void Record(double? milliseconds)
    {
        if (milliseconds.HasValue) Times.Add(milliseconds.Value);
        else Failures++;
    }
}
