using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Highland.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public async Task Production_Swagger_serves_local_assets_and_describes_every_secured_route()
    {
        await using var app = await pg.CreateAsync(demo: true);
        Assert.True(app.Services.GetRequiredService<IHostEnvironment>().IsProduction());
        var client = app.Client;
        var root = await client.GetFromJsonAsync<JsonElement>("/");
        Assert.Equal("/swagger/index.html", root.GetProperty("swagger").GetString());
        Assert.DoesNotContain("railway.app", root.GetProperty("reviewer_powershell").GetRawText());
        using var response = await client.GetAsync("/swagger");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("connect-src 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("swagger-ui-bundle.js", html);
        Assert.DoesNotContain("https://", html);
        var config = await client.GetStringAsync("/swagger/index.js");
        Assert.Contains("\"persistAuthorization\":false", config);
        Assert.Contains("validatorUrl = null", config);
        foreach (var asset in new[] { "swagger-ui-bundle.js", "swagger-ui-standalone-preset.js", "swagger-ui.css" })
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/swagger/" + asset)).StatusCode);

        var spec = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var components = spec.GetProperty("components");
        Assert.Equal("bearer", components.GetProperty("securitySchemes").GetProperty("Bearer").GetProperty("scheme").GetString());
        var paths = spec.GetProperty("paths");
        string[] anonymous = ["/", "/health", "/ready", "/demo/session", "/auth/token"];
        string[] required =
        [
            "/session", "/ingest", "/members/lookup", "/members/search", "/precontact", "/worklist", "/managers",
            "/outcomes", "/outcomes/history", "/admin/status", "/admin/audit", "/admin/provenance", "/admin/quarantine",
            "/admin/reviews", "/admin/reviews/acknowledge", "/admin/identity", "/admin/confirm-safety", "/admin/coverage",
            "/admin/coverage/history", "/metrics"
        ];
        foreach (var path in anonymous.Concat(required))
        {
            var operation = Assert.Single(paths.GetProperty(path).EnumerateObject()).Value;
            Assert.NotEmpty(operation.GetProperty("summary").GetString()!);
            Assert.Equal(1, operation.GetProperty("tags").GetArrayLength());
            var security = operation.GetProperty("security");
            if (anonymous.Contains(path))
                Assert.Equal(0, security.GetArrayLength());
            else
                Assert.Equal(0, security[0].GetProperty("Bearer").GetArrayLength());
        }
        Assert.False(paths.GetProperty("/demo/session").GetProperty("post").TryGetProperty("requestBody", out _));
        var schemas = components.GetProperty("schemas");
        var outcome = schemas.GetProperty("OutcomeRequest").GetProperty("properties");
        Assert.Equal("uuid", outcome.GetProperty("idempotency_key").GetProperty("format").GetString());
        Assert.Equal("date-time", outcome.GetProperty("occurred_at").GetProperty("format").GetString());
        Assert.Contains("wrong_number", schemas.GetProperty("Disposition").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
        var filters = schemas.GetProperty("WorklistRequest").GetProperty("properties");
        Assert.Equal(50, filters.GetProperty("limit").GetProperty("maximum").GetInt32());
        Assert.True(filters.TryGetProperty("care_manager", out _));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/worklist", new { })).StatusCode);
        using var demo = await DemoAsync(app);
        foreach (var route in new[] { "/ingest", "/worklist", "/admin/reviews" })
        {
            var example = paths.GetProperty(route).GetProperty("post").GetProperty("requestBody")
                .GetProperty("content").GetProperty("application/json").GetProperty("example");
            Assert.Equal(JsonValueKind.Object, example.ValueKind);
            Assert.Empty(example.EnumerateObject());
            await PostAsync(demo, route, example);
        }
    }
}
