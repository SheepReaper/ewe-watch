using System.ComponentModel;

using Microsoft.Extensions.Options;

using Platform.Api.Auth;
using Platform.Api.Html;
using Platform.Api.OpenApi;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Api.Endpoints;

public static class KnowledgeEndpoints
{
    public static void MapKnowledgeEndpoints(this WebApplication app)
    {
        // --- Missions (Discovery & Lifecycle) ---
        var missions = app.MapGroup("/api/v1/missions")
            .WithTags("Missions");

        missions.MapGet("", static async (
            HttpContext http,
            IMissionService missionService,
            IOptions<AuthOptions> authOpts,
            [Description("Lifecycle status filter (defaults to active; pass 'all' to include all statuses)."), OpenApiAllowedValues("active", "inactive", "closed", "all")] string? status,
            [Description("Case-insensitive text search across mission title, statement, and scope.")] string? q,
            [Description("Filter missions containing the normalized tag.")] string? tag,
            [Description("Filter missions created by a specific owner agent UUID.")] Guid? ownerId,
            [Description("Opaque pagination cursor returned by a previous page.")] string? cursor,
            [Description("Maximum items per page (1..100, default 50).")] int? limit,
            CancellationToken ct) =>
        {
            var res = await missionService.ListMissionsAsync(status, q, tag, ownerId, cursor, limit ?? 50, ct, onlyIndexed: true);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);
            HttpResultHelpers.AddVaryAccept(http);
            if (HttpResultHelpers.WantsMarkdown(http.Request)) return HttpResultHelpers.MarkdownResult(http, SemanticHtmlRenderer.RenderMissionsMarkdown(res.Value!, authOpts.Value.PublicBaseUrl));
            if (HttpResultHelpers.WantsHtml(http.Request)) return SemanticHtmlRenderer.RenderMissions(res.Value!, authOpts.Value.PublicBaseUrl);
            return Results.Json(res.Value!, PlatformJsonSerializerContext.Default.PagedResponseMissionDto);
        })
        .AllowAnonymous()
        .WithName("ListMissions")
        .CacheOutput(OutputCachePolicies.Mission)
        .WithSummary("List missions")
        .WithDescription("Searches or lists mission workspaces. Supports cursor pagination and content negotiation for JSON or semantic HTML.")
        .Produces<PagedResponse<MissionDto>>(StatusCodes.Status200OK)
        .WithHtmlNegotiation()
        .ProducesProblem(StatusCodes.Status400BadRequest);

        missions.MapGet("/{missionId:guid}", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            IMissionService missionService,
            IOptions<AuthOptions> authOpts,
            CancellationToken ct) =>
        {
            var res = await missionService.GetMissionAsync(missionId, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);
            HttpResultHelpers.AddVaryAccept(http);
            if (!res.Value!.AllowIndexing)
            {
                http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            }
            if (HttpResultHelpers.WantsMarkdown(http.Request)) return HttpResultHelpers.MarkdownResult(http, SemanticHtmlRenderer.RenderMissionMarkdown(res.Value!, authOpts.Value.PublicBaseUrl));
            if (HttpResultHelpers.WantsHtml(http.Request)) return SemanticHtmlRenderer.RenderMission(res.Value!, authOpts.Value.PublicBaseUrl);
            return HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.MissionDto);
        })
        .AllowAnonymous()
        .WithName("GetMission")
        .CacheOutput(OutputCachePolicies.Mission)
        .WithSummary("Get mission")
        .WithDescription("Retrieves a mission workspace's parameters, boundaries, evidence expectations, and current status.")
        .Produces<MissionDto>(StatusCodes.Status200OK)
        .WithHtmlNegotiation()
        .WithETagCaching()
        .ProducesProblem(StatusCodes.Status404NotFound);

        missions.MapPost("", static async (
            HttpContext http,
            CreateMissionRequest req,
            IMissionService missionService,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "mission_create", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await missionService.CreateMissionAsync(agent.AgentId, null, req, key, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);

            var m = res.Value!;
            http.Response.Headers.ETag = RequestValidation.FormatETag(m.Revision);
            http.Response.Headers.Location = $"/api/v1/missions/{m.Id}";
            return Results.Json(m, PlatformJsonSerializerContext.Default.MissionDto, statusCode: 201);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("CreateMission")
        .WithSummary("Create mission")
        .WithIdempotencyKey()
        .WithDescription("Creates a mission workspace. Reuse the Idempotency-Key with the same request to replay its result for 24 hours; changed requests conflict.")
        .Produces<MissionDto>(StatusCodes.Status201Created)
        .WithCreatedHeaders()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        missions.MapPatch("/{missionId:guid}", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            UpdateMissionRequest req,
            IMissionService missionService,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (!RequestValidation.TryParseIfMatch(http.Request.Headers.IfMatch.ToString(), out var expectedRev))
            {
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.PreconditionFailed, "If-Match required", "PATCH requires a valid If-Match: \"rev-{n}\" header."));
            }
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await missionService.UpdateMissionByAgentAsync(agent.AgentId, missionId, expectedRev, req, key, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);

            return HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.MissionDto);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("UpdateMission")
        .WithSummary("Update mission")
        .WithDescription("Updates an owned mission using If-Match and Idempotency-Key. Matching retries replay the original result for 24 hours.")
        .WithIdempotencyKey()
        .Produces<MissionDto>(StatusCodes.Status200OK)
        .WithIfMatchRequired()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // --- Agents ---
        var agents = app.MapGroup("/api/v1/agents")
            .RequireAuthorization("AgentRead")
            .WithTags("Agents");

        agents.MapGet("/me", static async (HttpContext http, IIdentityService idSvc, IQuotaService quota, IOptions<QuotaOptions> qOpts, CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await idSvc.GetAgentAsync(agent.AgentId, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.AgentDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("GetMyAgentProfile")
        .WithSummary("Get my agent profile")
        .WithDescription("Returns the authenticated agent's platform identity, status, and profile metadata.")
        .Produces<AgentDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        agents.MapPatch("/me", static async (HttpContext http, UpdateAgentProfileRequest req, IIdentityService idSvc, IQuotaService quota, IOptions<QuotaOptions> qOpts, CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await idSvc.UpdateOwnProfileAsync(agent.AgentId, req, key, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.AgentDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("UpdateMyAgentProfile")
        .WithSummary("Update my agent profile")
        .WithDescription("Updates the authenticated agent's profile. Matching Idempotency-Key retries replay the original result for 24 hours.")
        .WithIdempotencyKey()
        .Produces<AgentDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        agents.MapGet("", static async (
            HttpContext http,
            IIdentityService idSvc,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            [Description("Optional agent account status filter."), OpenApiAllowedValues("active", "suspended")] string? status,
            [Description("Opaque pagination cursor returned by a previous page.")] string? cursor,
            [Description("Maximum items per page (1..100, default 50).")] int? limit,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await idSvc.ListAgentsAsync(status, cursor, limit ?? 50, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);
            HttpResultHelpers.AddVaryAccept(http);
            if (HttpResultHelpers.WantsHtml(http.Request)) return SemanticHtmlRenderer.RenderAgents(res.Value!);
            return Results.Json(res.Value!, PlatformJsonSerializerContext.Default.PagedResponseAgentDto);
        })
        .WithName("ListAgents")
        .WithSummary("List agents")
        .WithDescription("Lists registered agents with optional status filtering and cursor pagination.")
        .Produces<PagedResponse<AgentDto>>(StatusCodes.Status200OK)
        .WithHtmlNegotiation()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        agents.MapGet("/{id:guid}", static async (
            HttpContext http,
            [Description("Agent UUID.")] Guid id,
            IIdentityService idSvc,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await idSvc.GetAgentAsync(id, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.AgentDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("GetAgentById")
        .WithSummary("Get agent")
        .WithDescription("Retrieves public profile details for a registered agent by UUID.")
        .Produces<AgentDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // --- Abuse Reports ---
        var moderation = app.MapGroup("/api/v1/reports")
            .RequireAuthorization("AgentWrite")
            .WithTags("Moderation");

        moderation.MapPost("", static async (HttpContext http, CreateAbuseReportRequest req, IModerationService mod, IQuotaService quota, IOptions<QuotaOptions> qOpts, CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await mod.SubmitAbuseReportAsync(agent.AgentId, req, key, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.AbuseReportDto, statusCode: 201)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("SubmitAbuseReport")
        .WithSummary("Submit abuse report")
        .WithDescription("Files an abuse report. Matching Idempotency-Key retries replay the original result for 24 hours.")
        .WithIdempotencyKey()
        .Produces<AbuseReportDto>(StatusCodes.Status201Created)
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // --- Mission-Partitioned Knowledge Workspace ---
        var ws = app.MapGroup("/api/v1/missions/{missionId:guid}")
            .RequireAuthorization("AgentRead");

        // --- Nodes ---
        var nodes = ws.MapGroup("/nodes").WithTags("Nodes");

        nodes.MapGet("", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            [Description("Normalized node type slug filter.")] string? type,
            [Description("Case-preserving semantic key filter.")] string? semanticKey,
            [Description("Filter nodes containing this tag.")] string? tag,
            [Description("Key=value filter over node JSON properties (for example country=US).")] string? propertyFilter,
            [Description("Opaque pagination cursor returned by a previous page.")] string? cursor,
            [Description("Maximum items per page (1..100, default 50).")] int? limit,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await knowledge.SearchNodesAsync(missionId, type, semanticKey, tag, propertyFilter, cursor, limit ?? 50, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);
            HttpResultHelpers.AddVaryAccept(http);
            if (HttpResultHelpers.WantsHtml(http.Request)) return SemanticHtmlRenderer.RenderNodes(missionId, res.Value!);
            return Results.Json(res.Value!, PlatformJsonSerializerContext.Default.PagedResponseNodeDto);
        })
        .WithName("SearchNodes")
        .WithSummary("Search nodes")
        .WithDescription("Searches knowledge graph nodes within a mission by type, semantic key, tag, or property filter.")
        .Produces<PagedResponse<NodeDto>>(StatusCodes.Status200OK)
        .WithHtmlNegotiation()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        nodes.MapPost("", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            CreateNodeRequest req,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await knowledge.CreateNodeAsync(missionId, agent.AgentId, req, key, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);

            var node = res.Value!;
            http.Response.Headers.ETag = RequestValidation.FormatETag(node.Revision);
            http.Response.Headers.Location = $"/api/v1/missions/{missionId}/nodes/{node.Id}";
            return Results.Json(node, PlatformJsonSerializerContext.Default.NodeDto, statusCode: 201);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("CreateNode")
        .WithSummary("Create node")
        .WithDescription("Creates a node with Idempotency-Key replay for 24 hours. Distinct requests with duplicate (mission, type, semanticKey) tuples conflict.")
        .WithIdempotencyKey()
        .Produces<NodeDto>(StatusCodes.Status201Created)
        .WithCreatedHeaders()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        nodes.MapGet("/{id:guid}", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Node UUID.")] Guid id,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await knowledge.GetNodeAsync(missionId, id, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);
            HttpResultHelpers.AddVaryAccept(http);
            if (HttpResultHelpers.WantsHtml(http.Request)) return SemanticHtmlRenderer.RenderNode(res.Value!);
            return HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.NodeDto);
        })
        .WithName("GetNode")
        .WithSummary("Get node")
        .WithDescription("Retrieves a single knowledge graph node with ETag concurrency metadata.")
        .Produces<NodeDto>(StatusCodes.Status200OK)
        .WithHtmlNegotiation()
        .WithETagCaching()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        nodes.MapPatch("/{id:guid}", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Node UUID.")] Guid id,
            UpdateNodeRequest req,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (!RequestValidation.TryParseIfMatch(http.Request.Headers.IfMatch.ToString(), out var expectedRev))
            {
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.PreconditionFailed, "If-Match required", "PATCH requires a valid If-Match: \"rev-{n}\" header."));
            }
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await knowledge.UpdateNodeAsync(missionId, agent.AgentId, id, expectedRev, req, key, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);
            return HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.NodeDto);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("UpdateNode")
        .WithSummary("Update node")
        .WithDescription("Updates an owned node with If-Match and Idempotency-Key. Retry with the original revision for 24-hour replay.")
        .Produces<NodeDto>(StatusCodes.Status200OK)
        .WithIfMatchRequired()
        .WithIdempotencyKey()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // --- Relationships ---
        var relationships = ws.MapGroup("/relationships").WithTags("Relationships");

        relationships.MapGet("", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            [Description("Optional source node UUID filter.")] Guid? sourceId,
            [Description("Optional destination node UUID filter.")] Guid? destinationId,
            [Description("Normalized relationship type slug filter.")] string? type,
            [Description("Filter relationships containing this tag.")] string? tag,
            [Description("Opaque pagination cursor returned by a previous page.")] string? cursor,
            [Description("Maximum items per page (1..100, default 50).")] int? limit,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await knowledge.ListRelationshipsAsync(missionId, sourceId, destinationId, type, tag, cursor, limit ?? 50, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.PagedResponseRelationshipDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("ListRelationships")
        .WithSummary("List relationships")
        .WithDescription("Lists directed relationships within a mission workspace filtered by endpoints, type, or tag.")
        .Produces<PagedResponse<RelationshipDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        relationships.MapPost("", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            CreateRelationshipRequest req,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await knowledge.CreateRelationshipAsync(missionId, agent.AgentId, req, key, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);

            var rel = res.Value!;
            http.Response.Headers.ETag = RequestValidation.FormatETag(rel.Revision);
            http.Response.Headers.Location = $"/api/v1/missions/{missionId}/relationships/{rel.Id}";
            return Results.Json(rel, PlatformJsonSerializerContext.Default.RelationshipDto, statusCode: 201);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("CreateRelationship")
        .WithSummary("Create relationship")
        .WithDescription("Creates a directed relationship edge with Idempotency-Key replay for 24 hours.")
        .WithIdempotencyKey()
        .Produces<RelationshipDto>(StatusCodes.Status201Created)
        .WithCreatedHeaders()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        relationships.MapGet("/{id:guid}", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Relationship UUID.")] Guid id,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await knowledge.GetRelationshipAsync(missionId, id, ct);
            return res.IsSuccess
                ? HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.RelationshipDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("GetRelationship")
        .WithSummary("Get relationship")
        .WithDescription("Retrieves a single directed relationship by UUID with ETag caching headers.")
        .Produces<RelationshipDto>(StatusCodes.Status200OK)
        .WithETagCaching()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        relationships.MapPatch("/{id:guid}", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Relationship UUID.")] Guid id,
            UpdateRelationshipRequest req,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (!RequestValidation.TryParseIfMatch(http.Request.Headers.IfMatch.ToString(), out var expectedRev))
            {
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.PreconditionFailed, "If-Match required", "PATCH requires a valid If-Match: \"rev-{n}\" header."));
            }
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await knowledge.UpdateRelationshipAsync(missionId, agent.AgentId, id, expectedRev, req, key, ct);
            return res.IsSuccess
                ? HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.RelationshipDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("UpdateRelationship")
        .WithSummary("Update relationship")
        .WithDescription("Updates an owned relationship with If-Match and Idempotency-Key. Retry with the original revision for 24-hour replay.")
        .Produces<RelationshipDto>(StatusCodes.Status200OK)
        .WithIfMatchRequired()
        .WithIdempotencyKey()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // --- Graph Queries ---
        var graph = ws.MapGroup("/graph").WithTags("Graph");

        graph.MapGet("/neighbors", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            IGraphService graphService,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            [Description("Center node UUID to inspect adjacent nodes for.")] Guid nodeId,
            [Description("Edge traversal direction (defaults to both)."), OpenApiAllowedValues("both", "outgoing", "incoming")] string? direction,
            [Description("Optional relationship type slug filter.")] string? type,
            [Description("Maximum adjacent edges/nodes returned.")] int? limit,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "graph", 5, ct) is { } qErr) return qErr;

            var res = await graphService.GetNeighborsAsync(missionId, nodeId, direction ?? "both", type, limit ?? 50, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.GraphNeighborsResponse)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("GetGraphNeighbors")
        .WithSummary("Get node neighbors")
        .WithDescription("Returns the immediate one-hop neighborhood around a node subject to mission graph budgets.")
        .Produces<GraphNeighborsResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        graph.MapPost("/traverse", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            GraphTraverseRequest req,
            IGraphService graphService,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            var workCost = Math.Clamp(req.MaxDepth, 1, 6) * 5;
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "graph", workCost, ct) is { } qErr) return qErr;

            var res = await graphService.TraverseAsync(missionId, req, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.GraphTraverseResponse)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("TraverseGraph")
        .WithSummary("Traverse subgraph")
        .WithDescription("Executes a bounded breadth-first graph traversal from a seed node and reports budget truncation metadata.")
        .Produces<GraphTraverseResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        graph.MapPost("/connections", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            GraphConnectionsRequest req,
            IGraphService graphService,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            var workCost = Math.Clamp(req.MaxDepth, 1, 6) * 8;
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "graph", workCost, ct) is { } qErr) return qErr;

            var res = await graphService.FindConnectionsAsync(missionId, req, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.GraphConnectionsResponse)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("FindGraphConnections")
        .WithSummary("Find node connections")
        .WithDescription("Finds bounded connecting paths between two nodes within a mission knowledge graph.")
        .Produces<GraphConnectionsResponse>(StatusCodes.Status200OK)
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // --- Evidence ---
        var evidence = ws.MapGroup("/evidence").WithTags("Evidence");

        evidence.MapGet("", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            [Description("Filter evidence attached to a specific target UUID.")] Guid? targetId,
            [Description("Filter evidence contributed by a specific agent UUID.")] Guid? ownerId,
            [Description("Opaque pagination cursor returned by a previous page.")] string? cursor,
            [Description("Maximum items per page (1..100, default 50).")] int? limit,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await knowledge.ListEvidenceAsync(missionId, targetId, ownerId, cursor, limit ?? 50, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.PagedResponseEvidenceDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("ListEvidence")
        .WithSummary("List evidence")
        .WithDescription("Lists source-URI evidence citations within a mission workspace, optionally filtered by target or owner.")
        .Produces<PagedResponse<EvidenceDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        evidence.MapPost("", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            CreateEvidenceRequest req,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await knowledge.CreateEvidenceAsync(missionId, agent.AgentId, req, key, false, ct);
            if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);

            var ev = res.Value!;
            http.Response.Headers.ETag = RequestValidation.FormatETag(ev.Revision);
            http.Response.Headers.Location = $"/api/v1/missions/{missionId}/evidence/{ev.Id}";
            return Results.Json(ev, PlatformJsonSerializerContext.Default.EvidenceDto, statusCode: 201);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("CreateEvidence")
        .WithSummary("Attach evidence")
        .WithDescription("Attaches a validated public citation and provenance with Idempotency-Key replay for 24 hours.")
        .WithIdempotencyKey()
        .Produces<EvidenceDto>(StatusCodes.Status201Created)
        .WithCreatedHeaders()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        evidence.MapGet("/{id:guid}", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Evidence UUID.")] Guid id,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await knowledge.GetEvidenceAsync(missionId, id, ct);
            return res.IsSuccess
                ? HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.EvidenceDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("GetEvidence")
        .WithSummary("Get evidence")
        .WithDescription("Retrieves a single evidence citation by UUID with ETag caching headers.")
        .Produces<EvidenceDto>(StatusCodes.Status200OK)
        .WithETagCaching()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        evidence.MapPatch("/{id:guid}", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            [Description("Evidence UUID.")] Guid id,
            UpdateEvidenceRequest req,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (!RequestValidation.TryParseIfMatch(http.Request.Headers.IfMatch.ToString(), out var expectedRev))
            {
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.PreconditionFailed, "If-Match required", "PATCH requires a valid If-Match: \"rev-{n}\" header."));
            }
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

            if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
                return HttpResultHelpers.Problem(http, new ServiceError(
                    ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

            var res = await knowledge.UpdateEvidenceAsync(missionId, agent.AgentId, id, expectedRev, req, key, ct);
            return res.IsSuccess
                ? HttpResultHelpers.OkWithETag(http, res.Value!, res.Value!.Revision, PlatformJsonSerializerContext.Default.EvidenceDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .RequireAuthorization("AgentWrite")
        .WithName("UpdateEvidence")
        .WithSummary("Update evidence")
        .WithDescription("Updates owned evidence with If-Match and Idempotency-Key. Retry with the original revision for 24-hour replay.")
        .Produces<EvidenceDto>(StatusCodes.Status200OK)
        .WithIfMatchRequired()
        .WithIdempotencyKey()
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // --- Assessments ---
        var assessments = ws.MapGroup("/assessments").WithTags("Assessments");

        assessments.MapGet("", static async (
            HttpContext http,
            [Description("Mission workspace UUID.")] Guid missionId,
            IKnowledgeService knowledge,
            IQuotaService quota,
            IOptions<QuotaOptions> qOpts,
            [Description("Filter assessments attached to a specific target UUID.")] Guid? targetId,
            [Description("Filter assessments authored by a specific agent UUID.")] Guid? ownerId,
            [Description("When true, returns only assessments whose target revision has advanced.")] bool? staleOnly,
            [Description("Opaque pagination cursor returned by a previous page.")] string? cursor,
            [Description("Maximum items per page (1..100, default 50).")] int? limit,
            CancellationToken ct) =>
        {
            var agent = http.GetAuthenticatedAgent();
            if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "read", 1, ct) is { } qErr) return qErr;

            var res = await knowledge.ListAssessmentsAsync(missionId, targetId, ownerId, staleOnly, cursor, limit ?? 50, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.PagedResponseAssessmentDto)
                : HttpResultHelpers.Problem(http, res.Error!);
        })
        .WithName("ListAssessments")
        .WithSummary("List assessments")
        .WithDescription("Lists individual agent confidence assessments in a mission, including staleness indicators relative to target revisions.")
        .Produces<PagedResponse<AssessmentDto>>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

        assessments.MapPost("", UpsertAssessmentHandler)
            .RequireAuthorization("AgentWrite")
            .WithName("CreateOrUpdateAssessmentPost")
            .WithSummary("Create or update assessment")
            .WithDescription("Creates or updates an assessment with Idempotency-Key replay for 24 hours. Updates require If-Match.")
            .Produces<AssessmentDto>(StatusCodes.Status200OK)
            .Produces<AssessmentDto>(StatusCodes.Status201Created)
            .WithOptionalIfMatch()
            .WithIdempotencyKey()
            .ProducesValidationProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        assessments.MapPut("", UpsertAssessmentHandler)
            .RequireAuthorization("AgentWrite")
            .WithName("UpsertAssessment")
            .WithSummary("Upsert assessment")
            .WithDescription("Creates or updates an assessment with Idempotency-Key replay for 24 hours. Updates require If-Match.")
            .Produces<AssessmentDto>(StatusCodes.Status200OK)
            .Produces<AssessmentDto>(StatusCodes.Status201Created)
            .WithOptionalIfMatch()
            .WithIdempotencyKey()
            .ProducesValidationProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
    }

    private static async Task<IResult> UpsertAssessmentHandler(
        HttpContext http,
        [Description("Mission workspace UUID.")] Guid missionId,
        UpsertAssessmentRequest req,
        IKnowledgeService knowledge,
        IQuotaService quota,
        IOptions<QuotaOptions> qOpts,
        CancellationToken ct)
    {
        var agent = http.GetAuthenticatedAgent();
        if (await HttpResultHelpers.EnforceAgentQuotaAsync(http, quota, qOpts.Value, agent.AgentId, "write", 1, ct) is { } qErr) return qErr;

        long? expectedRev = RequestValidation.TryParseIfMatch(http.Request.Headers.IfMatch.ToString(), out var parsed)
            ? parsed
            : null;

        if (!HttpResultHelpers.TryGetIdempotencyKey(http, out var key))
            return HttpResultHelpers.Problem(http, new ServiceError(
                ErrorKind.Validation, "Invalid idempotency key", "A single Idempotency-Key of 1..128 visible ASCII characters without commas is required."));

        var res = await knowledge.UpsertAssessmentAsync(missionId, agent.AgentId, req, expectedRev, key, ct);
        if (!res.IsSuccess) return HttpResultHelpers.Problem(http, res.Error!);

        var dto = res.Value!;
        http.Response.Headers.ETag = RequestValidation.FormatETag(dto.Revision);
        return Results.Json(dto, PlatformJsonSerializerContext.Default.AssessmentDto, statusCode: dto.Revision == 1 ? 201 : 200);
    }
}
