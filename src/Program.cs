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
    public static WebApplication Build(string[] args)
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
        builder.Services.AddSingleton<Database>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Database>());
        builder.Services.AddSingleton<Access>();
        builder.Services.AddSingleton(new Policy(builder.Configuration.GetRequiredSection("Policy").Get<PolicyOptions>()!));
        builder.Services.AddSingleton(new FixtureFeed(Path.Combine(AppContext.BaseDirectory, "fixtures")));
        builder.Services.AddSingleton<Projection>();
        builder.Services.AddSingleton<Ingestion>();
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
        });

        var app = builder.Build();
        app.UseRouting();
        app.UseRateLimiter();
        app.Use(ProtectRequest);
        app.MapGet("/", () => Results.Ok(new
        {
            service = "Highland Bluff member service",
            health = "GET /health",
            readiness = "GET /ready",
            authentication = "POST /auth/token with Authorization: Bearer <reviewer key>. Use the returned access_token as Bearer for 15 minutes.",
            start = "POST /ingest with {} to load the bundled synthetic export. GET /admin/status for run history and counts.",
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
            auth.ExchangeAsync(request, ct)).AllowAnonymous().RequireRateLimiting("exchange");
        app.MapGet("/session", (HttpContext context) => context.Caller());
        app.MapMembers();
        app.MapOutcomes();
        app.MapCoverage();
        app.MapReviews();
        app.MapPost("/ingest", async (IngestRequest? request, HttpContext context, FixtureFeed feed,
            Ingestion ingestion, CancellationToken ct) =>
        {
            var report = await ingestion.ImportAsync(context.Caller(), await feed.ReadAsync(ct), request?.Page, ct);
            var status = report.Status switch
            {
                "completed" => 200,
                "rejected" => report.Error == "invalid_page" ? 400 : 409,
                _ => 422
            };
            return Results.Json(report, statusCode: status);
        });
        app.MapGet("/admin/status", async (Database db, HttpContext context, CancellationToken ct) =>
        {
            await using var session = await db.OpenAsync(context.Caller(), ct);
            return Results.Content(await Status.ReadAsync(session, ct), "application/json");
        });
        return app;
    }

    public static Caller Caller(this HttpContext context) => (Caller)context.Items[typeof(Caller)]!;

    private static async Task ProtectRequest(HttpContext context, RequestDelegate next)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            if (context.Request.QueryString.HasValue)
            {
                context.Response.StatusCode = 400;
                return;
            }
            if (context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is null)
            {
                var auth = context.RequestServices.GetRequiredService<Access>();
                if (!auth.Configured || !context.RequestServices.GetRequiredService<Database>().Initialized)
                {
                    context.Response.StatusCode = 503;
                    return;
                }
                var caller = await auth.ValidateAsync(context.Request, context.RequestAborted);
                if (caller is null)
                {
                    context.Response.StatusCode = 401;
                    return;
                }
                context.Items[typeof(Caller)] = caller;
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
    }
}
