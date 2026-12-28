using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Highland;
using Highland.Feeds;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Highland.Tests;

// An isolated cluster for this test class; each test gets a fresh database and a real HTTP listener.
public sealed class Postgres : IAsyncLifetime
{
    private readonly string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private string? container;
    private int port;

    public Task InitializeAsync() => StartClusterAsync([], []);

    public async Task StartClusterAsync(string[] containerArgs, string[] serverArgs)
    {
        container = await Docker(["run", "--rm", "-d", "-p", "127.0.0.1::5432", "-e", "POSTGRES_PASSWORD",
            .. containerArgs, "postgres:17-alpine", .. serverArgs]);
        port = int.Parse((await Docker("port", container, "5432")).Split(':')[^1]);
    }

    public async Task DisposeAsync()
    {
        if (container is not null)
            await Docker("stop", "--time", "2", container);
    }

    private async Task<string> Docker(params string[] arguments)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, UseShellExecute = false };
        info.Environment["POSTGRES_PASSWORD"] = password;
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("docker_unavailable");
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("docker_command_failed");
        return output.Trim();
    }

    public async Task<TestService> CreateAsync(bool demo = false, IExportTransport? operatorSource = null)
    {
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = port, Username = "postgres", Database = "postgres", Password = password
        };
        var name = $"test_{Guid.NewGuid():N}";
        await using (var admin = NpgsqlDataSource.Create(settings.ConnectionString))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                try
                {
                    await using var command = admin.CreateCommand($"CREATE DATABASE {name}");
                    await command.ExecuteNonQueryAsync(timeout.Token);
                    break;
                }
                catch (NpgsqlException ex) when (ex.IsTransient)
                {
                    await Task.Delay(150, timeout.Token);
                }
            }
        }
        settings.Database = name;
        var service = new TestService(settings, operatorSource) { DemoEnabled = demo };
        await service.StartAsync();
        return service;
    }
}

public sealed class TestService(NpgsqlConnectionStringBuilder settings, IExportTransport? operatorSource = null) : IAsyncDisposable
{
    private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string leadSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private WebApplication app = null!;
    public HttpClient Client { get; private set; } = null!;
    public NpgsqlDataSource Source { get; } = NpgsqlDataSource.Create(settings.ConnectionString);
    public IServiceProvider Services => app.Services;
    public bool DemoEnabled { get; set; }
    public bool V1Enabled { get; set; } = true;
    public bool IngestPaused { get; set; }

    public async Task StartAsync(int? measureYear = null)
    {
        List<string> args = [
            $"--PGHOST={settings.Host}", $"--PGPORT={settings.Port}", $"--PGDATABASE={settings.Database}",
            $"--PGUSER={settings.Username}", $"--PGPASSWORD={settings.Password}", $"--HIGHLAND_API_KEY={secret}",
            $"--HIGHLAND_MATEO_KEY={leadSecret}", $"--HIGHLAND_REVIEW_SANDBOX={DemoEnabled}",
            $"--HIGHLAND_V1_ENABLED={V1Enabled}", $"--HIGHLAND_INGEST_PAUSED={IngestPaused}"
        ];
        if (measureYear.HasValue)
            args.Add($"--Policy:MeasureYear={measureYear}");
        app = ApiHost.Build([.. args], operatorSource);
        app.Urls.Clear();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            using var response = await Client.GetAsync("/ready", timeout.Token);
            if (response.IsSuccessStatusCode)
                break;
            if (measureYear.HasValue && app.Services.GetRequiredService<Database>().PolicyMismatch)
                break;
            await Task.Delay(100, timeout.Token);
        }
    }

    public async Task AuthorizeAsync(bool lead = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/token");
        request.Headers.Authorization = new("Bearer", lead ? leadSecret : secret);
        using var result = await Client.SendAsync(request);
        result.EnsureSuccessStatusCode();
        var json = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(900, json.GetProperty("expires_in").GetInt32());
        Client.DefaultRequestHeaders.Authorization = new("Bearer", json.GetProperty("access_token").GetString());
    }

    public async Task<HttpClient> SecondTenantAsync()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var cmd = Source.CreateCommand("""
            INSERT INTO tenants VALUES ('other');
            INSERT INTO access_tokens (digest, tenant, actor, expires_at)
            VALUES (@digest, 'other', 'practice', now() + interval '15 minutes');
            """);
        cmd.Parameters.AddWithValue("digest", SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        await cmd.ExecuteNonQueryAsync();
        var client = new HttpClient { BaseAddress = Client.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task RestartAsync(int? measureYear = null)
    {
        await StopAsync();
        await StartAsync(measureYear);
    }

    private async Task StopAsync()
    {
        Client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await Source.DisposeAsync();
    }
}

[Trait("Category", "Postgres")]
public sealed partial class ServiceTests(Postgres pg) : IClassFixture<Postgres>
{
    [Fact]
    public async Task Anonymous_expired_and_query_parameter_requests_are_refused()
    {
        await using var app = await pg.CreateAsync();
        var client = app.Client;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/auth/token", null)).StatusCode);
        await app.AuthorizeAsync();
        var session = await client.GetFromJsonAsync<JsonElement>("/session");
        Assert.Equal(Access.Tenant, session.GetProperty("tenant").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/session?debug=true")).StatusCode);
        await using var expire = app.Source.CreateCommand("UPDATE access_tokens SET expires_at = now()");
        await expire.ExecuteNonQueryAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/session")).StatusCode);
    }
}
