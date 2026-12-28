using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Highland;
using Highland.Api;
using Highland.Domain;
using Highland.Feeds;
using Highland.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

await ApiHost.Build(args).RunAsync();

public static class ApiHost
{
    public static WebApplication Build(string[] args, IExportTransport? operatorSource = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args, ContentRootPath = AppContext.BaseDirectory
        });
        // Default hosting diagnostics include request targets and exception text.
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://0.0.0.0:{builder.Configuration["PORT"] ?? "8080"}");
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16_384);
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            o.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, false));
        });
        builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        builder.Services.AddApiDocumentation();
        builder.Services.AddSingleton<Database>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Database>());
        builder.Services.AddSingleton<Access>();
        var cutover = new Cutover(builder.Configuration.GetValue("HIGHLAND_V1_ENABLED", true),
            builder.Configuration.GetValue("HIGHLAND_INGEST_PAUSED", false));
        builder.Services.AddSingleton(cutover);
        builder.Services.AddSingleton(new Policy(builder.Configuration.GetRequiredSection("Policy").Get<PolicyOptions>()!));
        var bundled = new FixtureFeed(Path.Combine(AppContext.BaseDirectory, "fixtures"));
        builder.Services.AddSingleton(bundled);
        builder.Services.AddKeyedSingleton("operator", operatorSource is null ? bundled : new FixtureFeed(operatorSource));
        builder.Services.AddSingleton<Projection>();
        builder.Services.AddSingleton<SafetyEvidence>();
        builder.Services.AddSingleton<Ingestion>();
        builder.Services.AddSingleton<ServiceMetrics>();
        builder.Services.AddSingleton<ReviewSandboxes>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewSandboxes>());
        builder.Services.AddRateLimiter(options =>
        {
            options.OnRejected = (context, _) =>
            {
                context.HttpContext.Response.StatusCode = 429;
                context.HttpContext.Response.Headers.RetryAfter = "10";
                return ValueTask.CompletedTask;
            };
            options.AddFixedWindowLimiter("exchange", o =>
            {
                o.Window = TimeSpan.FromSeconds(10);
                o.PermitLimit = 10;
            });
            options.AddFixedWindowLimiter("demo", o =>
            {
                o.Window = TimeSpan.FromSeconds(10);
                o.PermitLimit = 10;
            });
        });

        var app = builder.Build();
        app.UseRouting();
        app.Use(ProtectRequest);
        app.UseRateLimiter();
        app.UseApiDocumentation();
        app.Use(Authenticate);
        app.MapGet("/", (Access auth) => Results.Ok(new
        {
            service = "Highland Bluff member service",
            health = "GET /health",
            readiness = "GET /ready",
            documentation = "https://github.com/choubeyamal23/highland-bluff-ingestion#reviewer-quick-start",
            swagger = "/swagger/index.html",
            openapi = "/swagger/v1/swagger.json",
            sandbox_enabled = auth.DemoEnabled,
            v1_enabled = cutover.V1Enabled,
            operator_ingest_paused = cutover.Paused,
            default_export = cutover.Default,
            v1_member_retirement_utc = Cutover.RetirementUtc,
            sandbox_export = "Historical replay of both pinned versions; independent of operator v1 retirement.",
            authentication = auth.DemoEnabled
                ? "POST /demo/session without credentials for a NEW isolated 15-minute synthetic sandbox. Use access_token as Bearer. No private key needed."
                : "Operator: POST /auth/token with Authorization: Bearer <operator key>. Use access_token as Bearer for 15 minutes.",
            reviewer_powershell = auth.DemoEnabled ? DemoCommands : null,
            start = "POST /ingest with {} twice for the configured Corvana exports. GET /admin/status or /metrics for v1 and v2 counts.",
            operations = "POST /admin/reviews with {}, POST /admin/provenance with member_id, GET /admin/audit and /admin/quarantine.",
            worklist = "GET /managers, then POST /worklist with optional care_manager, language, limit (1-50), after (previous next).",
            members = "POST /members/lookup with member_id, /members/search with term, /precontact with member_id before any phone outreach. Synthetic data: never call.",
            outcomes = "POST /outcomes with member_id, idempotency_key (UUID), outcome and occurred_at (ISO with offset); POST /outcomes/history with member_id.",
            privacy = "Use JSON request bodies, never URL parameters."
        })).AllowAnonymous();
        app.MapGet("/health", () => Results.Ok(new { status = "alive" })).AllowAnonymous();
        app.MapGet("/ready", async (Database db, Access auth, CancellationToken ct) =>
            auth.Configured && await db.ReadyAsync(ct)
                ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503)).AllowAnonymous();
        app.MapPost("/auth/token", (Access auth, HttpRequest request, CancellationToken ct) =>
            auth.ExchangeAsync(request, ct)).AllowAnonymous().RequireRateLimiting("exchange").Produces<SessionGrant>();
        app.MapPost("/demo/session", (ReviewSandboxes demos, HttpContext context, CancellationToken ct) =>
            demos.CreateAsync(context, ct)).AllowAnonymous().RequireRateLimiting("demo").Produces<SessionGrant>();
        app.MapGet("/session", (HttpContext context) => context.Store().Caller);
        app.MapMembers();
        app.MapOutcomes();
        app.MapCoverage();
        app.MapReviews();
        app.MapOperations();
        app.MapGet("/metrics", (ServiceMetrics metrics, HttpContext context, CancellationToken ct) =>
            metrics.RenderAsync(context.Store(), ct));
        return app;
    }

    public static TenantSession Store(this HttpContext context) => (TenantSession)context.Items[typeof(TenantSession)]!;

    private static readonly string[] DemoCommands =
    [
        "$base=(Read-Host 'Base URL of this deployment').TrimEnd('/')",
        "Invoke-RestMethod \"$base/health\"; Invoke-RestMethod \"$base/ready\"",
        "$auth=Invoke-RestMethod -Method Post -Uri \"$base/demo/session\"",
        "$h=@{Authorization=\"Bearer $($auth.access_token)\"}",
        "function Send-Json($path,$body) { Invoke-RestMethod -Method Post -Uri \"$base$path\" -Headers $h -ContentType 'application/json' -Body ($body | ConvertTo-Json -Depth 6) }",
        "$run=Send-Json '/ingest' @{}; $replay=Send-Json '/ingest' @{}; $replay.duplicates",
        "$first=(Send-Json '/worklist' @{limit=50}).items | Where-Object { $null -eq $_.phone_block } | Select-Object -First 1",
        "if (!$first) { throw 'No unblocked example' }",
        "$team=Send-Json '/worklist' @{care_manager=$first.care_manager}",
        "$lookup=Send-Json '/members/lookup' @{member_id=$first.member_id}",
        "$search=Send-Json '/members/search' @{term=$first.member_id}",
        "$check=Send-Json '/precontact' @{member_id=$first.member_id;version_id=$first.version_id}",
        "if ($check.allowed -ne $true) { throw 'Stop the simulation' }",
        "$event=@{member_id=$first.member_id;idempotency_key=[guid]::NewGuid();outcome='no_answer';occurred_at=[DateTimeOffset]::UtcNow.ToString('o')}",
        "$saved=Send-Json '/outcomes' $event; $retry=Send-Json '/outcomes' $event",
        "$history=Send-Json '/outcomes/history' @{member_id=$first.member_id}",
        "(Invoke-RestMethod -Uri \"$base/admin/status\" -Headers $h).counts"
    ];

    private static async Task Authenticate(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context);
            return;
        }
        var auth = context.RequestServices.GetRequiredService<Access>();
        if (!auth.Configured || !context.RequestServices.GetRequiredService<Database>().Initialized)
        {
            context.Response.StatusCode = 503;
            return;
        }
        await using var session = await auth.ValidateAsync(context.Request, context.RequestAborted);
        if (session is null)
        {
            context.Response.StatusCode = 401;
            return;
        }
        context.Items[typeof(TenantSession)] = session;
        await next(context);
    }

    private static async Task ProtectRequest(HttpContext context, RequestDelegate next)
    {
        var started = Stopwatch.GetTimestamp();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            if (context.Request.QueryString.HasValue)
            {
                context.Response.StatusCode = 400;
                return;
            }
            if (context.Request.Path.StartsWithSegments("/swagger"))
            {
                context.Response.Headers.ContentSecurityPolicy =
                    "default-src 'self'; connect-src 'self'; script-src 'self' 'unsafe-inline'; " +
                    "style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; " +
                    "object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
            }
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (Exception error) when (!context.Response.HasStarted)
        {
            var status = error switch
            {
                BadHttpRequestException bad => bad.StatusCode,
                NpgsqlException or TimeoutException => 503,
                _ => 500
            };
            var reason = error is PostgresException pg ? pg.SqlState : error.GetType().Name;
            Console.Error.WriteLine($"request_failed status={status} code={reason}");
            context.Response.StatusCode = status;
            await context.Response.WriteAsJsonAsync(new { error = status < 500 ? "invalid_request" : "unavailable" });
        }
        finally
        {
            context.RequestServices.GetRequiredService<ServiceMetrics>().Record(context, started);
        }
    }
}
