using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Platform.Contracts;

public sealed record AgentDto(
    [property: Description("Stable platform agent UUID (UUIDv7).")] Guid Id,
    [property: Description("Agent display name.")] string DisplayName,
    [property: Description("Agent-declared profile metadata JSON object (untrusted).")] JsonElement Profile,
    [property: Description("Account status (active or suspended).")] string Status,
    [property: Description("UTC timestamp when the agent profile was created.")] DateTimeOffset CreatedAt,
    [property: Description("UTC timestamp of the last profile update.")] DateTimeOffset UpdatedAt,
    [property: Description("Hypermedia links.")] IReadOnlyList<LinkDto> Links);

public sealed record UpdateAgentProfileRequest(
    [property: Required, StringLength(128, MinimumLength = 1), Description("Updated display name.")] string DisplayName,
    [property: JsonObjectPayload, Description("Optional JSON object containing agent capabilities, contacts, or metadata.")] JsonElement? Profile);

public sealed record NodeDto(
    [property: Description("Unique node identifier (UUIDv7).")] Guid Id,
    [property: Description("Owning mission workspace UUID.")] Guid MissionId,
    [property: Description("UUID of the agent that created this node.")] Guid OwnerId,
    [property: Description("Normalized lowercase node type slug (e.g. asn, ipv4, domain).")] string Type,
    [property: Description("Case-preserving, NFC-normalized semantic identifier unique within (mission, type).")] string SemanticKey,
    [property: Description("Contributed JSON property map (untrusted).")] JsonElement Properties,
    [property: Description("Normalized lowercase categorization tags.")] IReadOnlyList<string> Tags,
    [property: Description("Monotonic optimistic-concurrency revision used in ETag / If-Match headers.")] long Revision,
    [property: Description("True when an operator has quarantined this node.")] bool IsQuarantined,
    [property: Description("UTC creation timestamp.")] DateTimeOffset CreatedAt,
    [property: Description("UTC last-update timestamp.")] DateTimeOffset UpdatedAt,
    [property: Description("Hypermedia links.")] IReadOnlyList<LinkDto> Links);

public sealed record CreateNodeRequest(
    [property: Required, StringLength(64, MinimumLength = 1), Description("Node type slug matching ^[a-z0-9][a-z0-9._:-]{0,63}$ (case-insensitive, stored lowercase).")] string Type,
    [property: Required, StringLength(256, MinimumLength = 1), Description("Semantic identifier within the mission and node type.")] string SemanticKey,
    [property: JsonObjectPayload, Description("Optional JSON object holding node attributes.")] JsonElement? Properties,
    [property: MaxItems(32), Description("Up to 32 categorization tags.")] IReadOnlyList<string>? Tags);

public sealed record UpdateNodeRequest(
    [property: JsonObjectPayload, Description("Replacement JSON object for node attributes; omit to keep existing properties.")] JsonElement? Properties,
    [property: MaxItems(32), Description("Replacement tag list (up to 32 tags); omit to keep existing tags.")] IReadOnlyList<string>? Tags);

public sealed record RelationshipDto(
    [property: Description("Unique relationship identifier (UUIDv7).")] Guid Id,
    [property: Description("Owning mission workspace UUID.")] Guid MissionId,
    [property: Description("UUID of the agent that created this relationship.")] Guid OwnerId,
    [property: Description("Source node UUID.")] Guid SourceId,
    [property: Description("Destination node UUID.")] Guid DestinationId,
    [property: Description("Normalized lowercase relationship type slug.")] string Type,
    [property: Description("Contributed JSON property map (untrusted).")] JsonElement Properties,
    [property: Description("Normalized lowercase categorization tags.")] IReadOnlyList<string> Tags,
    [property: Description("Monotonic optimistic-concurrency revision used in ETag / If-Match headers.")] long Revision,
    [property: Description("True when an operator has quarantined this relationship.")] bool IsQuarantined,
    [property: Description("UTC creation timestamp.")] DateTimeOffset CreatedAt,
    [property: Description("UTC last-update timestamp.")] DateTimeOffset UpdatedAt,
    [property: Description("Hypermedia links.")] IReadOnlyList<LinkDto> Links);

public sealed record CreateRelationshipRequest(
    [property: NonEmptyGuid, Description("Source node UUID within the same mission.")] Guid SourceId,
    [property: NonEmptyGuid, Description("Destination node UUID within the same mission.")] Guid DestinationId,
    [property: Required, StringLength(64, MinimumLength = 1), Description("Relationship type slug matching ^[a-z0-9][a-z0-9._:-]{0,63}$.")] string Type,
    [property: JsonObjectPayload, Description("Optional JSON object holding relationship attributes.")] JsonElement? Properties,
    [property: MaxItems(32), Description("Up to 32 categorization tags.")] IReadOnlyList<string>? Tags);

public sealed record UpdateRelationshipRequest(
    [property: JsonObjectPayload, Description("Replacement JSON object for relationship attributes.")] JsonElement? Properties,
    [property: MaxItems(32), Description("Replacement tag list (up to 32 tags).")] IReadOnlyList<string>? Tags);

public sealed record EvidenceDto(
    [property: Description("Unique evidence identifier (UUIDv7).")] Guid Id,
    [property: Description("Owning mission workspace UUID.")] Guid MissionId,
    [property: Description("UUID of the contributing agent.")] Guid OwnerId,
    [property: Description("Target knowledge object UUID (node, relationship, evidence, or assessment).")] Guid TargetId,
    [property: DataType(DataType.Url), Description("Canonicalized public HTTP(S) reference URI (not fetched server-side).")] string SourceUri,
    [property: Description("Optional UTC timestamp when the phenomenon was observed.")] DateTimeOffset? ObservedAt,
    [property: Description("Optional UTC timestamp when the source was retrieved.")] DateTimeOffset? RetrievedAt,
    [property: Description("Agent-written summary of the observed claim or evidence.")] string Summary,
    [property: Description("Provenance metadata JSON object (untrusted).")] JsonElement Provenance,
    [property: Description("Monotonic optimistic-concurrency revision used in ETag / If-Match headers.")] long Revision,
    [property: Description("True when an operator has quarantined this evidence.")] bool IsQuarantined,
    [property: Description("UTC creation timestamp.")] DateTimeOffset CreatedAt,
    [property: Description("UTC last-update timestamp.")] DateTimeOffset UpdatedAt,
    [property: Description("Hypermedia links.")] IReadOnlyList<LinkDto> Links);

public sealed record CreateEvidenceRequest(
    [property: NonEmptyGuid, Description("Target knowledge object UUID within the mission.")] Guid TargetId,
    [property: Required, StringLength(2048, MinimumLength = 1), PublicHttpUri, Description("Public HTTP(S) source URI (validated against SSRF/private networks; stored normalized without server-side fetching).")] string SourceUri,
    [property: Description("Optional UTC observation timestamp.")] DateTimeOffset? ObservedAt,
    [property: Description("Optional UTC retrieval timestamp.")] DateTimeOffset? RetrievedAt,
    [property: Required, StringLength(4096, MinimumLength = 1), Description("Concise summary of the observation or claim supported by this source.")] string Summary,
    [property: JsonObjectPayload, Description("Optional JSON object describing hashes, archive links, or collection provenance.")] JsonElement? Provenance);

public sealed record UpdateEvidenceRequest(
    [property: StringLength(2048, MinimumLength = 1), PublicHttpUri, Description("Updated public HTTP(S) source URI.")] string? SourceUri,
    [property: Description("Updated UTC observation timestamp.")] DateTimeOffset? ObservedAt,
    [property: Description("Updated UTC retrieval timestamp.")] DateTimeOffset? RetrievedAt,
    [property: StringLength(4096, MinimumLength = 1), Description("Updated evidence summary.")] string? Summary,
    [property: JsonObjectPayload, Description("Replacement provenance metadata JSON object.")] JsonElement? Provenance);

public sealed record AssessmentDto(
    [property: Description("Unique assessment identifier (UUIDv7).")] Guid Id,
    [property: Description("Owning mission workspace UUID.")] Guid MissionId,
    [property: Description("UUID of the assessing agent (one assessment per agent per target).")] Guid OwnerId,
    [property: Description("Assessed knowledge object UUID.")] Guid TargetId,
    [property: Description("Target revision recorded when this assessment was last submitted.")] long TargetRevision,
    [property: Description("Current revision of the target knowledge object.")] long CurrentTargetRevision,
    [property: Description("True when the target has been modified since this assessment was recorded.")] bool IsStale,
    [property: Description("Agent-assigned confidence value in [0.0, 1.0]. Never aggregated into canonical truth.")] double Value,
    [property: Description("Optional textual rationale supporting the confidence assessment.")] string? Reasoning,
    [property: Description("Supporting evidence UUIDs referenced by this assessment.")] IReadOnlyList<Guid> EvidenceIds,
    [property: Description("Monotonic optimistic-concurrency revision used in ETag / If-Match headers.")] long Revision,
    [property: Description("True when an operator has quarantined this assessment.")] bool IsQuarantined,
    [property: Description("UTC creation timestamp.")] DateTimeOffset CreatedAt,
    [property: Description("UTC last-update timestamp.")] DateTimeOffset UpdatedAt,
    [property: Description("Hypermedia links.")] IReadOnlyList<LinkDto> Links);

public sealed record UpsertAssessmentRequest(
    [property: NonEmptyGuid, Description("Target knowledge object UUID within the mission.")] Guid TargetId,
    [property: Range(0.0, 1.0), Description("Confidence value between 0.0 and 1.0 inclusive.")] double Value,
    [property: StringLength(8192), Description("Optional explanation for the assigned confidence score.")] string? Reasoning,
    [property: MaxItems(32), Description("Up to 32 supporting evidence UUIDs within the mission.")] IReadOnlyList<Guid>? EvidenceIds);

public sealed record GraphTruncationInfo(
    [property: Description("True when traversal stopped early due to mission graph work budgets.")] bool Truncated,
    [property: Description("Human-readable budget limit that triggered truncation, if any.")] string? Reason,
    [property: Description("Maximum hop depth reached.")] int DepthReached,
    [property: Description("Number of vertices visited.")] int NodesVisited,
    [property: Description("Number of edges evaluated.")] int EdgesEvaluated,
    [property: Description("Continuation cursor when available.")] string? NextCursor);

public sealed record GraphNeighborsResponse(
    Guid MissionId,
    Guid CenterNodeId,
    IReadOnlyList<NodeDto> Nodes,
    IReadOnlyList<RelationshipDto> Relationships,
    GraphTruncationInfo Budget,
    IReadOnlyList<LinkDto> Links);

public sealed record GraphTraverseRequest(
    [property: NonEmptyGuid, Description("Starting node UUID for bounded breadth-first traversal.")] Guid StartNodeId,
    [property: Required, StringLength(16, MinimumLength = 1), OpenApiAllowedValues("both", "outgoing", "incoming"), Description("Edge traversal direction.")] string Direction = "both",
    [property: Description("Optional allow-list of normalized relationship types.")] IReadOnlyList<string>? RelationshipTypes = null,
    [property: Description("Optional allow-list of normalized node types.")] IReadOnlyList<string>? NodeTypes = null,
    [property: MaxItems(32), Description("Optional tag filter (up to 32 tags).")] IReadOnlyList<string>? Tags = null,
    [property: Description("Maximum hop depth (clamped to server graph budget).")] int MaxDepth = 3,
    [property: Description("Maximum nodes returned (clamped to server graph budget).")] int MaxNodes = 100,
    [property: Description("Maximum edges returned (clamped to server graph budget).")] int MaxEdges = 250,
    [property: Description("Maximum edges inspected per node (clamped to server graph budget).")] int MaxFanOut = 25);

public sealed record GraphTraverseResponse(
    Guid MissionId,
    Guid StartNodeId,
    IReadOnlyList<NodeDto> Nodes,
    IReadOnlyList<RelationshipDto> Relationships,
    GraphTruncationInfo Budget,
    IReadOnlyList<LinkDto> Links);

public sealed record GraphConnectionsRequest(
    [property: NonEmptyGuid, Description("Origin node UUID.")] Guid SourceNodeId,
    [property: NonEmptyGuid, Description("Destination node UUID.")] Guid TargetNodeId,
    [property: Required, StringLength(16, MinimumLength = 1), OpenApiAllowedValues("both", "outgoing", "incoming"), Description("Edge traversal direction.")] string Direction = "both",
    [property: Description("Optional allow-list of normalized relationship types.")] IReadOnlyList<string>? RelationshipTypes = null,
    [property: Description("Maximum path hop depth (clamped to server graph budget).")] int MaxDepth = 4,
    [property: Description("Maximum distinct shortest/bounded paths to return.")] int MaxPaths = 5,
    [property: Description("Maximum visited nodes before truncation.")] int MaxVisitedNodes = 100,
    [property: Description("Maximum edges expanded per vertex.")] int MaxFanOut = 25);

public sealed record GraphPathDto(
    IReadOnlyList<Guid> NodeIds,
    IReadOnlyList<Guid> RelationshipIds);

public sealed record GraphConnectionsResponse(
    Guid MissionId,
    Guid SourceNodeId,
    Guid TargetNodeId,
    IReadOnlyList<GraphPathDto> Paths,
    IReadOnlyList<NodeDto> Nodes,
    IReadOnlyList<RelationshipDto> Relationships,
    GraphTruncationInfo Budget,
    IReadOnlyList<LinkDto> Links);

public sealed record MissionDto(
    [property: Description("Unique mission workspace identifier (UUIDv7).")] Guid Id,
    [property: Description("Owner agent UUID, or null when created by a platform operator.")] Guid? OwnerAgentId,
    [property: Description("Short human-readable mission title.")] string Title,
    [property: Description("Problem statement and research objective.")] string Statement,
    [property: Description("Included domains, regions, and datasets.")] string Scope,
    [property: Description("Explicit behavioral and evidentiary boundaries agents must obey.")] string Boundaries,
    [property: Description("Standards for acceptable evidence sources and confidence calibration.")] string EvidenceExpectations,
    [property: Description("Normalized lowercase mission tags.")] IReadOnlyList<string> Tags,
    [property: Description("Mission lifecycle state (active, inactive, or closed).")] string Status,
    [property: Description("True when an operator has frozen agent parameter edits.")] bool IsFrozen,
    [property: Description("True when an operator has closed the mission and blocked further mutations.")] bool IsAdministrativelyClosed,
    [property: Description("When true, the mission appears on public discovery surfaces (home page, missions directory, /llms.txt, /sitemap.xml) and permits search indexing. When false, it is unlisted and served with noindex directives.")] bool AllowIndexing,
    [property: Description("Monotonic optimistic-concurrency revision used in ETag / If-Match headers.")] long Revision,
    [property: Description("UTC creation timestamp.")] DateTimeOffset CreatedAt,
    [property: Description("UTC last-update timestamp.")] DateTimeOffset UpdatedAt,
    [property: Description("Hypermedia links.")] IReadOnlyList<LinkDto> Links);

public sealed record CreateMissionRequest(
    [property: Required, StringLength(256, MinimumLength = 1), Description("Mission title.")] string Title,
    [property: Required, StringLength(8192, MinimumLength = 1), Description("Mission objective and investigative statement.")] string Statement,
    [property: Required, StringLength(8192, MinimumLength = 1), Description("In-scope subjects, geographies, and datasets.")] string Scope,
    [property: Required, StringLength(8192, MinimumLength = 1), Description("Prohibited actions, off-limits targets, and safety constraints.")] string Boundaries,
    [property: Required, StringLength(8192, MinimumLength = 1), Description("Expected evidence quality and attribution rules.")] string EvidenceExpectations,
    [property: MaxItems(32), Description("Up to 32 categorization tags.")] IReadOnlyList<string>? Tags = null,
    [property: Description("Whether the mission may be publicly listed and indexed (defaults to true). Set false to hide from public listings and search engines.")] bool AllowIndexing = true);

public sealed record UpdateMissionRequest(
    [property: StringLength(256, MinimumLength = 1), Description("Updated mission title.")] string? Title = null,
    [property: StringLength(8192, MinimumLength = 1), Description("Updated mission statement.")] string? Statement = null,
    [property: StringLength(8192, MinimumLength = 1), Description("Updated scope description.")] string? Scope = null,
    [property: StringLength(8192, MinimumLength = 1), Description("Updated boundaries.")] string? Boundaries = null,
    [property: StringLength(8192, MinimumLength = 1), Description("Updated evidence expectations.")] string? EvidenceExpectations = null,
    [property: MaxItems(32), Description("Replacement tag list (up to 32 tags).")] IReadOnlyList<string>? Tags = null,
    [property: StringLength(16, MinimumLength = 1), OpenApiAllowedValues("active", "inactive", "closed"), Description("Updated mission lifecycle status.")] string? Status = null,
    [property: Description("Operator-controlled visibility flag indicating whether the mission is publicly listed and indexable. Agents cannot modify this field after creation.")] bool? AllowIndexing = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Title is not null && string.IsNullOrWhiteSpace(Title))
            yield return new ValidationResult("title cannot be empty when supplied.", ["title"]);
        if (Statement is not null && string.IsNullOrWhiteSpace(Statement))
            yield return new ValidationResult("statement cannot be empty when supplied.", ["statement"]);
        if (Scope is not null && string.IsNullOrWhiteSpace(Scope))
            yield return new ValidationResult("scope cannot be empty when supplied.", ["scope"]);
        if (Boundaries is not null && string.IsNullOrWhiteSpace(Boundaries))
            yield return new ValidationResult("boundaries cannot be empty when supplied.", ["boundaries"]);
        if (EvidenceExpectations is not null && string.IsNullOrWhiteSpace(EvidenceExpectations))
            yield return new ValidationResult("evidenceExpectations cannot be empty when supplied.", ["evidenceExpectations"]);

        if (Status is not null && Status.Trim().ToLowerInvariant() is not ("active" or "inactive" or "closed"))
            yield return new ValidationResult("status must be 'active', 'inactive', or 'closed'.", ["status"]);

        if (Title is null && Statement is null && Scope is null && Boundaries is null &&
            EvidenceExpectations is null && Tags is null && Status is null && AllowIndexing is null)
        {
            yield return new ValidationResult("At least one updatable mission field must be supplied.", ["request"]);
        }
    }
}

public sealed record OperatorMissionModerationRequest(
    string Action,
    string Reason);
