using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
using Swashbuckle.AspNetCore.SwaggerUI;

namespace Highland.Api;

public static class ApiDocumentation
{
    public static void AddApiDocumentation(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "Highland Bluff member service",
                Version = "v1",
                Description = """
                    Synthetic review: **POST /demo/session** with no credentials or body. Copy only the returned
                    `access_token` into **Authorize** (no `Bearer` prefix). Reuse that 15-minute session.
                    Execute **POST /ingest** twice with `{}`, then **POST /worklist** with `{}`.
                    Replace `PASTE_MEMBER_ID` in JSON bodies with a returned `member_id`. Never call the numbers.
                    Review sessions are isolated and temporary. Reloading the UI clears authorization.
                    """
            });
            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "opaque",
                Description = "Paste only access_token from POST /demo/session. Never enter an operator credential."
            });
            options.TagActionsBy(api => [GuideFor(api).Category]);
            options.OperationFilter<OperationGuide>();
            options.SchemaFilter<RequestRules>();
        });
    }

    public static void UseApiDocumentation(this WebApplication app)
    {
        app.UseSwagger();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("./v1/swagger.json", "Highland Bluff v1");
            options.DocumentTitle = "Highland Bluff API";
            options.DocExpansion(DocExpansion.List);
            options.ConfigObject.ValidatorUrl = null;
            options.ConfigObject.PersistAuthorization = false;
        });
    }

    private const string Lookup = """{"member_id":"PASTE_MEMBER_ID"}""";
    private const string Version = "00000000-0000-0000-0000-000000000000";

    private sealed record Guide(string Category, string Summary, string Response, string? Example = null, string? Note = null);

    private static Guide GuideFor(ApiDescription api) => api.RelativePath?.Trim('/') switch
    {
        "demo/session" => new("1. Start here", "Start a new 15-minute synthetic sandbox",
            "access_token, token_type and expires_in. Paste the token alone in Authorize.",
            Note: "No body or credentials. Each request starts a separate empty tenant; do not repeat to refresh a session."),
        "session" => new("1. Start here", "Check your current scope", "Server-selected tenant and actor."),
        "ingest" => new("2. Import", "Load Corvana v1 and v2, or replay one export",
            "Run ID, per-version member rows and new facts, claims, duplicates, rejections and changed records.", "{}",
            "Use {} twice in a demo: overlap replay returns 128 duplicates and zero changes. Select version v1, v2 or both. Page replay applies to v1 after a complete import. Operator v1 retirement and pause are shown at GET /. After retirement, {} reads v2 plus metadata and claims; pause rejects new operator imports only."),
        "admin/status" => new("2. Import", "Inspect counts, run history and last error",
            "Counts, latest 20 runs, historical error, unresolved quarantine and reviews."),
        "worklist" => new("3. Members and outreach", "Get a ranked worklist",
            "items ordered by open gap count descending, then member_id ascending; next is the next cursor or null.", "{}",
            "Optional care_manager, language, unassigned and limit (1-50). Pass next as after with the same filters. Listing is not permission to call."),
        "managers" => new("3. Members and outreach", "Discover current care-manager partitions",
            "Array of care_manager and listed counts. A null manager is unassigned."),
        "members/lookup" => new("3. Members and outreach", "Look up a golden record by any current alias",
            "Golden identity, aliases, version_id, assignment, language, open/closed gaps and contact flags.", Lookup),
        "members/search" => new("3. Members and outreach", "Search current IDs, names or phone",
            "Deduplicated items and next cursor.", """{"term":"PASTE_MEMBER_ID"}""",
            "ID or name prefix, or exact normalized phone. For another page, copy next into after."),
        "precontact" => new("3. Members and outreach", "Recheck phone eligibility immediately before outreach",
            "allowed, reason, version_id and checked_at. Blocked responses have no usable number.", Lookup,
            "Optionally supply the observed version_id. An error is never permission. This deployment is synthetic."),
        "outcomes" => new("4. Outcomes", "Record a synthetic outreach result or retry it",
            "Same idempotent request: replayed with the original entry_id.",
            $$"""{"member_id":"PASTE_MEMBER_ID","idempotency_key":"{{Guid.NewGuid()}}","outcome":"no_answer","occurred_at":"{{DateTimeOffset.UtcNow:O}}"}""",
            "Replace the ID. Reuse the exact body for a retry. Use a fresh UUID for each different event. Optional version_id attributes a delayed report to the earlier phone."),
        "outcomes/history" => new("4. Outcomes", "Read the durable outcome history",
            "items in descending event-time order and next cursor.", Lookup),
        "admin/reviews" => new("5. Practice review", "Inspect safety and routine cases",
            "items with reasons, due times, escalation, aliases and versions; next_offset for paging.", "{}"),
        "admin/reviews/acknowledge" => new("5. Practice review", "Acknowledge a routine flag",
            "Audit reference. Contact restrictions are not removed.",
            $$"""{"member_id":"PASTE_MEMBER_ID","version_id":"{{Version}}","reason":"wrong_number"}""",
            "Replace all three fields using a current routine review."),
        "admin/identity" => new("5. Practice review", "Link corroborated candidates or separate a linked pair",
            "Audit reference and number of changed projections.",
            $$"""{"member_id":"PASTE_MEMBER_ID","other_id":"PASTE_OTHER_ALIAS","version_id":"{{Version}}","other_version_id":"{{Version}}","decision":"separate"}""",
            "Use current IDs and versions. For a linked pair send its version twice. A split creates safety holds."),
        "admin/confirm-safety" => new("5. Practice review", "Confirm current safe evidence (consent lead only)",
            "Confirmation reference. Does not grant missing consent.",
            $$"""{"member_id":"PASTE_MEMBER_ID","version_id":"{{Version}}","reason":"safety_confirmation"}""",
            "Not available to review sandboxes or practice sessions."),
        "admin/coverage" => new("5. Practice review", "Assign temporary coverage for one member",
            "Reference to the temporary assignment.",
            $$"""{"member_id":"PASTE_MEMBER_ID","care_manager":"backup","starts_at":"{{DateTimeOffset.UtcNow:O}}","ends_at":"{{DateTimeOffset.UtcNow.AddDays(1):O}}"}""",
            "The start is inclusive, the end exclusive. Overlapping assignments are rejected."),
        "admin/coverage/history" => new("5. Practice review", "Read recent temporary assignments",
            "Latest 50 coverage intervals for the member.", Lookup),
        "admin/provenance" => new("6. Operations", "Trace field and gap evidence",
            "Current version, alias relationships, source hashes and outcome references.", Lookup),
        "admin/audit" => new("6. Operations", "Read recent committed actions", "Latest 100 scoped audit receipts."),
        "admin/quarantine" => new("6. Operations", "Inspect active dead letters",
            "Oldest 100 active errors, their scope and timestamps; no raw records."),
        "metrics" => new("6. Operations", "Read tenant metrics", "Prometheus text including highland_member_facts_by_version for v1 and v2."),
        "health" => new("6. Operations", "Check liveness", "The process is alive."),
        "ready" => new("6. Operations", "Check readiness", "Database, schema and access configuration are ready."),
        "auth/token" => new("6. Operations", "Operator bootstrap only",
            "A short-lived session for the configured operator.",
            Note: "Requires a separate private credential outside Swagger. Reviewers must use POST /demo/session."),
        "" => new("6. Operations", "Read entry instructions", "Public links and local reviewer workflow."),
        _ => throw new InvalidOperationException("undocumented_operation")
    };

    private sealed class OperationGuide : IOperationFilter
    {
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            var api = context.ApiDescription;
            var guide = GuideFor(api);
            var route = api.RelativePath?.Trim('/');
            var anonymous = api.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any();
            operation.Summary = guide.Summary;
            operation.Description = guide.Note ?? guide.Response;
            operation.Security = anonymous ? [] :
                [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", context.Document)] = [] }];
            if (guide.Example is not null && operation.RequestBody?.Content is { } body)
                foreach (var media in body.Values.OfType<OpenApiMediaType>())
                    // OpenAPI.NET elides empty JsonObject instances, causing the UI to invent invalid filters.
                    media.Example = guide.Example == "{}" ? JsonValue.Create(new object()) : JsonNode.Parse(guide.Example);

            var responses = operation.Responses ??= new OpenApiResponses();
            void Describe(string status, string text)
            {
                if (responses.TryGetValue(status, out var item) && item is OpenApiResponse response)
                    response.Description = text;
                else
                    responses[status] = new OpenApiResponse { Description = text };
            }
            if (route == "admin/coverage")
                responses.Remove("200");
            Describe(route == "admin/coverage" ? "201" : "200", guide.Response);
            if (!anonymous || route == "auth/token")
                Describe("401", "Missing, invalid or expired credentials.");
            if (api.HttpMethod == "POST")
                Describe("400", "Invalid JSON, unexpected field or invalid input.");
            if (guide.Example == Lookup || route is "outcomes" or "admin/identity" or "admin/confirm-safety"
                or "admin/coverage" or "admin/reviews/acknowledge")
                Describe("404", "No matching record in this tenant.");
            if (route is "ingest" or "outcomes" or "admin/coverage" or "admin/identity"
                or "admin/confirm-safety" or "admin/reviews/acknowledge")
                Describe("409", "Conflicting request, stale version or unmet prerequisite. Inspect the safe error code.");
            if (route is "auth/token" or "demo/session") Describe("429", "Rate or capacity limit reached. Respect Retry-After.");
            if (route == "demo/session") Describe("404", "Sandbox provisioning is disabled.");
            if (route == "outcomes") Describe("201", "New event recorded. Keep the returned entry_id.");
            if (route == "ingest") Describe("422", "Partial or failed input. Inspect admin status and quarantine.");
            if (route == "admin/confirm-safety") Describe("403", "Consent lead authorization required.");
            if (route is not ("" or "health")) Describe("503", "Required dependency unavailable; fail closed.");
        }
    }

    private sealed class RequestRules : ISchemaFilter
    {
        public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
        {
            if (schema is not OpenApiSchema model || model.Properties is null)
                return;
            string[] required = context.Type.Name switch
            {
                nameof(LookupRequest) or nameof(PrecontactRequest) or nameof(HistoryRequest) => ["member_id"],
                nameof(SearchRequest) => ["term"],
                nameof(RankCursor) => ["score", "member_id"],
                nameof(OutcomeCursor) => ["occurred_at", "entry_id"],
                nameof(OutcomeRequest) => ["member_id", "outcome", "occurred_at", "idempotency_key"],
                nameof(CoverageRequest) => ["member_id", "care_manager", "starts_at", "ends_at"],
                nameof(ReviewAction) => ["member_id", "version_id", "reason"],
                nameof(IdentityAction) => ["member_id", "other_id", "version_id", "other_version_id", "decision"],
                _ => []
            };
            if (required.Length > 0)
                model.Required = required.ToHashSet(StringComparer.Ordinal);
            foreach (var (name, property) in model.Properties)
            {
                if (property is not OpenApiSchema field)
                    continue;
                if (required.Contains(name))
                    field.Type &= ~JsonSchemaType.Null;
                if (name is "starts_at" or "ends_at" or "occurred_at") field.Format = "date-time";
                if (name == "limit")
                {
                    field.Minimum = "1";
                    field.Maximum = "50";
                }
                if (name == "decision") field.Enum = [JsonValue.Create("link"), JsonValue.Create("separate")];
            }
        }
    }
}
