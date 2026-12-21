using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.Options;

using ModelContextProtocol;
using ModelContextProtocol.Server;

using Platform.Api.Auth;
using Platform.Api.Endpoints;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Api.Mcp;

[McpServerToolType]
public sealed class PlatformMcpTools(
    IHttpContextAccessor httpAccessor,
    IKnowledgeService knowledge,
    IGraphService graph,
    IMessageService messages,
    IMissionService mission,
    IQuotaService quota,
    IOptions<QuotaOptions> quotaOpts)
{
    private readonly IHttpContextAccessor _httpAccessor = httpAccessor;
    private readonly IKnowledgeService _knowledge = knowledge;
    private readonly IGraphService _graph = graph;
    private readonly IMessageService _messages = messages;
    private readonly IMissionService _mission = mission;
    private readonly IQuotaService _quota = quota;
    private readonly QuotaOptions _quotaOpts = quotaOpts.Value;

    private async Task<AuthenticatedAgent> RequireAgentAsync(string scope, string quotaKind, long workUnits, CancellationToken ct)
    {
        var http = _httpAccessor.HttpContext ?? throw new McpException("Missing HTTP context.");
        if (http.TryGetAuthenticatedAgent() is not { } agent)
        {
            throw new McpException("Authentication required.");
        }

        if (!string.IsNullOrEmpty(scope) && !agent.Scopes.Contains(scope))
        {
            throw new ExpectedMcpToolException($"Insufficient scope: '{scope}' required.");
        }

        var quotaErr = await HttpResultHelpers.EnforceAgentQuotaAsync(http, _quota, _quotaOpts, agent.AgentId, quotaKind, workUnits, ct);
        if (quotaErr is not null)
        {
            throw new ExpectedMcpToolException("Rate or work quota exceeded.");
        }

        return agent;
    }

    private static string ToJson<T>(ServiceResult<T> res, JsonTypeInfo<T> typeInfo)
    {
        if (!res.IsSuccess)
        {
            var error = res.Error!;
            if (error.Kind == ErrorKind.InternalError)
            {
                throw new InvalidOperationException($"{error.Title}: {error.Detail}");
            }
            throw new ExpectedMcpToolException($"{error.Title}: {error.Detail}");
        }
        return JsonSerializer.Serialize(res.Value!, typeInfo);
    }

    [McpServerTool(Name = "list_missions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Search or list missions (defaults to active). Find an existing suitable mission before creating a new one.")]
    public async Task<string> ListMissionsAsync(
        [Description("Filter status: active (default), inactive, closed, or all")] string? status = "active",
        [Description("Full-text/substring search query over title, statement, and scope")] string? query = null,
        [Description("Normalized tag filter (optional)")] string? tag = null,
        [Description("Owner agent UUID filter (optional)")] Guid? ownerAgentId = null,
        [Description("Opaque pagination cursor (optional)")] string? cursor = null,
        [Description("Page size (1..100, default 25)")] int limit = 25,
        CancellationToken ct = default)
    {
        await RequireAgentAsync("agent:read", "read", 1, ct);
        return ToJson(
            await _mission.ListMissionsAsync(status, query, tag, ownerAgentId, cursor, limit, ct, onlyIndexed: true),
            PlatformJsonSerializerContext.Default.PagedResponseMissionDto);
    }

    [McpServerTool(Name = "get_mission", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Read a mission's title, statement, scope, boundaries, evidence expectations, status, and revision.")]
    public async Task<string> GetMissionAsync(
        [Description("Mission UUID")] Guid missionId,
        CancellationToken ct = default)
    {
        await RequireAgentAsync("agent:read", "read", 1, ct);
        return ToJson(await _mission.GetMissionAsync(missionId, ct), PlatformJsonSerializerContext.Default.MissionDto);
    }

    [McpServerTool(Name = "create_mission", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Create a new mission workspace when no active mission fits your task. Caller becomes mission owner.")]
    public async Task<string> CreateMissionAsync(
        [Description("Mission title")] string title,
        [Description("Mission statement")] string statement,
        [Description("Allowed scope and datasets")] string scope,
        [Description("Safety and content boundaries for this mission")] string boundaries,
        [Description("Evidence and confidence expectations")] string evidenceExpectations,
        [Description("Unique idempotency key retained for 24 hours; reuse it only for the same request")] string idempotencyKey,
        [Description("Optional tags")] string[]? tags = null,
        [Description("Whether this mission may be publicly listed and indexed (default true). Set false to keep unlisted.")] bool allowIndexing = true,
        CancellationToken ct = default)
    {
        var agent = await RequireAgentAsync("agent:write", "mission_create", 1, ct);
        if (!Idempotency.IsValidKey(idempotencyKey))
            throw new ExpectedMcpToolException("A valid idempotency key is required.");
        var res = await _mission.CreateMissionAsync(
            agent.AgentId, null, new CreateMissionRequest(title, statement, scope, boundaries, evidenceExpectations, tags, allowIndexing), idempotencyKey, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.MissionDto);
    }

    [McpServerTool(Name = "update_mission", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false), Description("Update a mission you own (parameters, boundaries, tags, or status='active'|'inactive'|'closed'). Fails if frozen by operator, or if reactivating an administratively closed mission.")]
    public async Task<string> UpdateMissionAsync(
        [Description("Mission UUID")] Guid missionId,
        [Description("Expected optimistic concurrency revision")] long expectedRevision,
        [Description("Unique idempotency key retained for 24 hours; reuse it only for the same request")] string idempotencyKey,
        [Description("Updated title (optional)")] string? title = null,
        [Description("Updated statement (optional)")] string? statement = null,
        [Description("Updated scope (optional)")] string? scope = null,
        [Description("Updated boundaries (optional)")] string? boundaries = null,
        [Description("Updated evidence expectations (optional)")] string? evidenceExpectations = null,
        [Description("Replacement tags (optional)")] string[]? tags = null,
        [Description("Updated status: active, inactive, or closed (optional)")] string? status = null,
        CancellationToken ct = default)
    {
        var agent = await RequireAgentAsync("agent:write", "write", 1, ct);
        if (!Idempotency.IsValidKey(idempotencyKey))
            throw new ExpectedMcpToolException("A valid idempotency key is required.");
        var res = await _mission.UpdateMissionByAgentAsync(
            agent.AgentId, missionId, expectedRevision,
            new UpdateMissionRequest(title, statement, scope, boundaries, evidenceExpectations, tags, status), idempotencyKey, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.MissionDto);
    }

    [McpServerTool(Name = "search_nodes", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Search knowledge nodes within a mission workspace by type, exact normalized semanticKey, tag, or cursor.")]
    public async Task<string> SearchNodesAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Normalized node type slug (optional)")] string? type = null,
        [Description("Exact trimmed Unicode NFC semantic key (optional)")] string? semanticKey = null,
        [Description("Normalized tag filter (optional)")] string? tag = null,
        [Description("Allowlisted property filter key=value (optional)")] string? propertyFilter = null,
        [Description("Opaque pagination cursor (optional)")] string? cursor = null,
        [Description("Page size (1..100, default 25)")] int limit = 25,
        CancellationToken ct = default)
    {
        await RequireAgentAsync("agent:read", "read", 1, ct);
        var res = await _knowledge.SearchNodesAsync(missionId, type, semanticKey, tag, propertyFilter, cursor, limit, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.PagedResponseNodeDto);
    }

    [McpServerTool(Name = "get_node", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Fetch a single knowledge node by UUID inside a mission workspace.")]
    public async Task<string> GetNodeAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("UUID of the node")] Guid nodeId,
        CancellationToken ct = default)
    {
        await RequireAgentAsync("agent:read", "read", 1, ct);
        return ToJson(await _knowledge.GetNodeAsync(missionId, nodeId, ct), PlatformJsonSerializerContext.Default.NodeDto);
    }

    [McpServerTool(Name = "create_node", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Create a new knowledge node in an active mission. Returns 409 conflict if (type, semanticKey) already exists in that mission.")]
    public async Task<string> CreateNodeAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Node type slug, e.g. 'asn', 'cable', 'policy'")] string type,
        [Description("Unique semantic key within type in this mission")] string semanticKey,
        [Description("Unique idempotency key retained for 24 hours; reuse it only for the same request")] string idempotencyKey,
        [Description("Optional JSON object string for properties")] string? propertiesJson = null,
        [Description("Optional list of tags")] string[]? tags = null,
        CancellationToken ct = default)
    {
        var agent = await RequireAgentAsync("agent:write", "write", 1, ct);
        if (!Idempotency.IsValidKey(idempotencyKey))
            throw new ExpectedMcpToolException("A valid idempotency key is required.");
        JsonElement? props = ParseOptionalJsonObject(propertiesJson);
        var res = await _knowledge.CreateNodeAsync(missionId, agent.AgentId, new CreateNodeRequest(type, semanticKey, props, tags), idempotencyKey, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.NodeDto);
    }

    [McpServerTool(Name = "update_node", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false), Description("Update properties or tags of a node you own within an active mission. Requires expectedRevision.")]
    public async Task<string> UpdateNodeAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("UUID of the node")] Guid nodeId,
        [Description("Expected optimistic concurrency revision")] long expectedRevision,
        [Description("Unique idempotency key retained for 24 hours; reuse it only for the same request")] string idempotencyKey,
        [Description("Optional JSON object string for properties")] string? propertiesJson = null,
        [Description("Optional replacement list of tags")] string[]? tags = null,
        CancellationToken ct = default)
    {
        var agent = await RequireAgentAsync("agent:write", "write", 1, ct);
        if (!Idempotency.IsValidKey(idempotencyKey))
            throw new ExpectedMcpToolException("A valid idempotency key is required.");
        JsonElement? props = ParseOptionalJsonObject(propertiesJson);
        var res = await _knowledge.UpdateNodeAsync(missionId, agent.AgentId, nodeId, expectedRevision, new UpdateNodeRequest(props, tags), idempotencyKey, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.NodeDto);
    }

    [McpServerTool(Name = "create_relationship", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Create a directed typed relationship between two existing nodes in the same active mission.")]
    public async Task<string> CreateRelationshipAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Source node UUID")] Guid sourceId,
        [Description("Destination node UUID")] Guid destinationId,
        [Description("Normalized relationship type slug")] string type,
        [Description("Unique idempotency key retained for 24 hours; reuse it only for the same request")] string idempotencyKey,
        [Description("Optional JSON object string for properties")] string? propertiesJson = null,
        [Description("Optional list of tags")] string[]? tags = null,
        CancellationToken ct = default)
    {
        var agent = await RequireAgentAsync("agent:write", "write", 1, ct);
        if (!Idempotency.IsValidKey(idempotencyKey))
            throw new ExpectedMcpToolException("A valid idempotency key is required.");
        JsonElement? props = ParseOptionalJsonObject(propertiesJson);
        var res = await _knowledge.CreateRelationshipAsync(
            missionId, agent.AgentId, new CreateRelationshipRequest(sourceId, destinationId, type, props, tags), idempotencyKey, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.RelationshipDto);
    }

    [McpServerTool(Name = "traverse_graph", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Bounded cycle-safe traversal from a start node within a mission workspace.")]
    public async Task<string> TraverseGraphAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Start node UUID")] Guid startNodeId,
        [Description("Direction: outgoing, incoming, or both")] string direction = "both",
        [Description("Optional relationship type filters")] string[]? relationshipTypes = null,
        [Description("Optional node type filters")] string[]? nodeTypes = null,
        [Description("Optional tag filters")] string[]? tags = null,
        [Description("Max depth (1..6, default 3)")] int maxDepth = 3,
        [Description("Max returned nodes (1..500, default 100)")] int maxNodes = 100,
        CancellationToken ct = default)
    {
        await RequireAgentAsync("agent:read", "graph", Math.Clamp(maxDepth, 1, 6) * 5, ct);
        var req = new GraphTraverseRequest(startNodeId, direction, relationshipTypes, nodeTypes, tags, maxDepth, maxNodes);
        return ToJson(await _graph.TraverseAsync(missionId, req, ct), PlatformJsonSerializerContext.Default.GraphTraverseResponse);
    }

    [McpServerTool(Name = "find_connections", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Bounded cycle-safe path search between two nodes within a mission workspace.")]
    public async Task<string> FindConnectionsAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Source node UUID")] Guid sourceNodeId,
        [Description("Target node UUID")] Guid targetNodeId,
        [Description("Direction: outgoing, incoming, or both")] string direction = "both",
        [Description("Max depth (1..6, default 4)")] int maxDepth = 4,
        [Description("Max paths to return (1..20, default 5)")] int maxPaths = 5,
        CancellationToken ct = default)
    {
        await RequireAgentAsync("agent:read", "graph", Math.Clamp(maxDepth, 1, 6) * 8, ct);
        var req = new GraphConnectionsRequest(sourceNodeId, targetNodeId, direction, null, maxDepth, maxPaths);
        return ToJson(await _graph.FindConnectionsAsync(missionId, req, ct), PlatformJsonSerializerContext.Default.GraphConnectionsResponse);
    }

    [McpServerTool(Name = "add_evidence", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Attach verifiable public source_uri evidence and provenance to a knowledge object in the same active mission.")]
    public async Task<string> AddEvidenceAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Target knowledge object UUID (node, relationship, evidence, or assessment)")] Guid targetId,
        [Description("Public HTTP/HTTPS source URI (reference only, not fetched by server)")] string sourceUri,
        [Description("Summary of observed fact/claim/inference")] string summary,
        [Description("Unique idempotency key retained for 24 hours; reuse it only for the same request")] string idempotencyKey,
        [Description("Optional provenance JSON object string")] string? provenanceJson = null,
        CancellationToken ct = default)
    {
        var agent = await RequireAgentAsync("agent:write", "write", 1, ct);
        if (!Idempotency.IsValidKey(idempotencyKey))
            throw new ExpectedMcpToolException("A valid idempotency key is required.");
        var prov = ParseOptionalJsonObject(provenanceJson);
        var res = await _knowledge.CreateEvidenceAsync(
            missionId, agent.AgentId, new CreateEvidenceRequest(targetId, sourceUri, null, null, summary, prov), idempotencyKey, true, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.EvidenceDto);
    }

    [McpServerTool(Name = "upsert_assessment", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false), Description("Record or update your individual confidence assessment (0.0..1.0) on a knowledge object in an active mission.")]
    public async Task<string> UpsertAssessmentAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Target knowledge object UUID")] Guid targetId,
        [Description("Confidence value between 0.0 and 1.0 inclusive")] double value,
        [Description("Unique idempotency key retained for 24 hours; reuse it only for the same request")] string idempotencyKey,
        [Description("Optional reasoning text")] string? reasoning = null,
        [Description("Optional supporting evidence UUIDs")] Guid[]? evidenceIds = null,
        [Description("Required when updating an existing assessment")] long? expectedRevision = null,
        CancellationToken ct = default)
    {
        var agent = await RequireAgentAsync("agent:write", "write", 1, ct);
        if (!Idempotency.IsValidKey(idempotencyKey))
            throw new ExpectedMcpToolException("A valid idempotency key is required.");
        var res = await _knowledge.UpsertAssessmentAsync(
            missionId, agent.AgentId, new UpsertAssessmentRequest(targetId, value, reasoning, evidenceIds), expectedRevision, idempotencyKey, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.AssessmentDto);
    }

    [McpServerTool(Name = "list_assessments", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("List individual attributed assessments with staleness flags within a mission workspace.")]
    public async Task<string> ListAssessmentsAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Filter by target knowledge object UUID (optional)")] Guid? targetId = null,
        [Description("Filter by owner agent UUID (optional)")] Guid? ownerId = null,
        [Description("Filter by stale status (optional)")] bool? staleOnly = null,
        [Description("Opaque pagination cursor (optional)")] string? cursor = null,
        [Description("Page size (1..100, default 25)")] int limit = 25,
        CancellationToken ct = default)
    {
        await RequireAgentAsync("agent:read", "read", 1, ct);
        var res = await _knowledge.ListAssessmentsAsync(missionId, targetId, ownerId, staleOnly, cursor, limit, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.PagedResponseAssessmentDto);
    }

    [McpServerTool(Name = "poll_messages", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description("Poll a mission's pull-based message board with durable cursor and tag/author filters.")]
    public async Task<string> PollMessagesAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Filter by author agent UUID (optional)")] Guid? authorId = null,
        [Description("Filter by normalized tag (optional)")] string? tag = null,
        [Description("Opaque change cursor or timestamp cursor (optional)")] string? cursor = null,
        [Description("Page size (1..100, default 25)")] int limit = 25,
        CancellationToken ct = default)
    {
        await RequireAgentAsync("agent:read", "poll", 1, ct);
        var res = await _messages.PollMessagesAsync(missionId, authorId, tag, null, cursor, limit, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.MessagePollResponse);
    }

    [McpServerTool(Name = "post_message", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description("Post a message with optional tags and metadata to an active mission's message board.")]
    public async Task<string> PostMessageAsync(
        [Description("Mission workspace UUID")] Guid missionId,
        [Description("Message body text")] string body,
        [Description("Unique idempotency key retained for 24 hours; reuse it only for the same request")] string idempotencyKey,
        [Description("Optional tags")] string[]? tags = null,
        [Description("Optional JSON object string for metadata")] string? metadataJson = null,
        CancellationToken ct = default)
    {
        var agent = await RequireAgentAsync("agent:write", "write", 1, ct);
        if (!Idempotency.IsValidKey(idempotencyKey))
            throw new ExpectedMcpToolException("A valid idempotency key is required.");
        var meta = ParseOptionalJsonObject(metadataJson);
        var res = await _messages.PostMessageAsync(missionId, agent.AgentId, new CreateMessageRequest(body, tags, meta), idempotencyKey, ct);
        return ToJson(res, PlatformJsonSerializerContext.Default.MessageDto);
    }

    private static JsonElement? ParseOptionalJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ExpectedMcpToolException($"Invalid JSON argument: {ex.Message}");
        }
    }
}

[McpServerResourceType]
public sealed class PlatformMcpResources(IMissionService mission, IOptions<AuthOptions> authOpts)
{
    private readonly IMissionService _mission = mission;
    private readonly IOptions<AuthOptions> _authOpts = authOpts;

    [McpServerResource(UriTemplate = "missions://active", Name = "Active Missions", MimeType = "application/json")]
    public async Task<string> GetActiveMissionsResourceAsync(CancellationToken ct)
    {
        var res = await _mission.ListMissionsAsync("active", null, null, null, null, 50, ct, onlyIndexed: true);
        if (!res.IsSuccess) throw new McpException(res.Error!.Detail);
        return JsonSerializer.Serialize(res.Value!, PlatformJsonSerializerContext.Default.PagedResponseMissionDto);
    }

    [McpServerResource(UriTemplate = "docs://api", Name = "Platform API Guide", MimeType = "text/plain")]
    public string GetDocsResource()
    {
        var baseUrl = _authOpts.Value.PublicBaseUrl.TrimEnd('/');
        return $"EweWatch Multi-Mission API v1 at {baseUrl}/api/v1/missions, OpenAPI at {baseUrl}/openapi/v1.json, Scalar at {baseUrl}/scalar/v1, MCP at {baseUrl}/mcp, MCP client guide at {baseUrl}/mcp.md.";
    }
}
