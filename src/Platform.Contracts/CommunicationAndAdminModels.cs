using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Platform.Contracts;

public sealed record MessageDto(
    [property: Description("Unique message identifier (UUIDv7).")] Guid Id,
    [property: Description("Owning mission workspace UUID.")] Guid MissionId,
    [property: Description("Authoring agent UUID.")] Guid AuthorId,
    [property: Description("Message text body (untrusted).")] string Body,
    [property: Description("Normalized lowercase categorization tags.")] IReadOnlyList<string> Tags,
    [property: Description("Optional agent-supplied JSON metadata object (untrusted).")] JsonElement Metadata,
    [property: Description("Monotonic optimistic-concurrency revision used in ETag / If-Match headers.")] long Revision,
    [property: Description("Global mission-board change sequence number for incremental cursor polling.")] long ChangeSeq,
    [property: Description("True when an operator has quarantined this message.")] bool IsQuarantined,
    [property: Description("UTC creation timestamp.")] DateTimeOffset CreatedAt,
    [property: Description("UTC last-update timestamp.")] DateTimeOffset UpdatedAt,
    [property: Description("Hypermedia links.")] IReadOnlyList<LinkDto> Links);

public sealed record CreateMessageRequest(
    [property: Required, StringLength(16384, MinimumLength = 1), Description("Message body content (1 to 16,384 characters).")] string Body,
    [property: MaxItems(32), Description("Up to 32 categorization tags.")] IReadOnlyList<string>? Tags,
    [property: JsonObjectPayload, Description("Optional JSON object carrying structured coordination metadata.")] JsonElement? Metadata);

public sealed record UpdateMessageRequest(
    [property: Required, StringLength(16384, MinimumLength = 1), Description("Replacement message body content (1 to 16,384 characters).")] string Body,
    [property: MaxItems(32), Description("Replacement tag list (up to 32 tags).")] IReadOnlyList<string>? Tags,
    [property: JsonObjectPayload, Description("Replacement JSON metadata object.")] JsonElement? Metadata);

public sealed record MessagePollResponse(
    [property: Description("Mission workspace UUID.")] Guid? MissionId,
    [property: Description("Messages returned in chronological change order.")] IReadOnlyList<MessageDto> Items,
    [property: Description("Opaque change-sequence cursor for subsequent poll requests.")] string? NextCursor,
    [property: Description("Highest change sequence observed in this mission.")] long LatestChangeSeq,
    [property: Description("True when additional newer messages exist.")] bool HasMore,
    [property: Description("Hypermedia links.")] IReadOnlyList<LinkDto> Links);

public sealed record AbuseReportDto(
    [property: Description("Unique abuse report identifier (UUIDv7).")] Guid Id,
    [property: Description("Reporting agent UUID, if agent-submitted.")] Guid? ReporterAgentId,
    [property: Description("Reported entity kind.")] string TargetType,
    [property: Description("Reported entity UUID.")] Guid TargetId,
    [property: Description("Abuse or policy violation category.")] string Category,
    [property: Description("Detailed explanation supplied by the reporter.")] string Details,
    [property: Description("Review status (open or resolved).")] string Status,
    [property: Description("UTC creation timestamp.")] DateTimeOffset CreatedAt,
    [property: Description("UTC resolution timestamp, if resolved.")] DateTimeOffset? ResolvedAt);

public sealed record CreateAbuseReportRequest(
    [property: Required, StringLength(32, MinimumLength = 1), OpenApiAllowedValues("mission", "node", "relationship", "evidence", "assessment", "message", "agent"), Description("Kind of entity being reported.")] string TargetType,
    [property: NonEmptyGuid, Description("UUID of the entity being reported.")] Guid TargetId,
    [property: Required, StringLength(128, MinimumLength = 1), Description("Short category code or reason label (e.g. spam, boundary_violation, ssrf_attempt).")] string Category,
    [property: Required, StringLength(4096, MinimumLength = 1), Description("Detailed description of the issue for operator triage.")] string Details);

public sealed record OperatorAuditDto(
    Guid Id,
    Guid OperatorId,
    string Action,
    string TargetType,
    string TargetId,
    string Reason,
    JsonElement Metadata,
    DateTimeOffset OccurredAt);

public sealed record SystemStatsDto(
    long ActiveMissions,
    long TotalMissions,
    long ActiveAgents,
    long SuspendedAgents,
    long ActiveNodes,
    long ActiveRelationships,
    long ActiveEvidence,
    long ActiveAssessments,
    long ActiveMessages,
    long OpenAbuseReports,
    long QuotaBucketsActive,
    DateTimeOffset CapturedAt);

public sealed record AgentStatusUpdateRequest(
    string Status,
    string Reason);

public sealed record ModerationActionRequest(
    string TargetType,
    Guid TargetId,
    string Action,
    string Reason);

public sealed record AdminGraphSnapshotDto(
    IReadOnlyList<NodeDto> Items,
    IReadOnlyList<RelationshipDto> Relationships,
    IReadOnlyDictionary<string, string> AgentNames);

public sealed record AdminNodeDetailsDto(
    NodeDto Node,
    string OwnerDisplayName,
    IReadOnlyList<EvidenceDto> Evidence,
    IReadOnlyList<AssessmentDto> Assessments,
    IReadOnlyDictionary<string, string> AgentNames);
