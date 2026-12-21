using Platform.Contracts;

namespace Platform.Core;

public enum ErrorKind
{
    Validation,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,
    PreconditionFailed,
    RateLimited,
    InternalError
}

public sealed record ServiceError(
    ErrorKind Kind,
    string Title,
    string Detail,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    IReadOnlyList<LinkDto>? Links = null,
    int? RetryAfterSeconds = null);

public readonly struct ServiceResult<T>
{
    public T? Value { get; }
    public ServiceError? Error { get; }
    public bool IsSuccess => Error is null;

    private ServiceResult(T value)
    {
        Value = value;
        Error = null;
    }

    private ServiceResult(ServiceError error)
    {
        Value = default;
        Error = error;
    }

    public static ServiceResult<T> Ok(T value) => new(value);
    public static ServiceResult<T> Fail(ServiceError error) => new(error);
}

public sealed record AuthenticatedAgent(
    Guid AgentId,
    string Issuer,
    string Subject,
    string DisplayName,
    string Status,
    IReadOnlySet<string> Scopes);

public sealed record AuthenticatedOperator(
    Guid OperatorId,
    string Issuer,
    string Subject,
    string DisplayName,
    string Status,
    string CsrfToken);

public interface IIdentityService
{
    Task<ServiceResult<AuthenticatedAgent>> ResolveOrProvisionAgentAsync(
        string issuer,
        string subject,
        string? preferredDisplayName,
        IReadOnlySet<string> scopes,
        CancellationToken ct);

    Task<ServiceResult<AgentDto>> GetAgentAsync(Guid agentId, CancellationToken ct);
    Task<ServiceResult<AgentDto>> UpdateOwnProfileAsync(Guid agentId, UpdateAgentProfileRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<PagedResponse<AgentDto>>> ListAgentsAsync(string? statusFilter, string? cursor, int limit, CancellationToken ct);

    Task<ServiceResult<AuthenticatedOperator>> ResolveOrProvisionOperatorAsync(
        string issuer,
        string subject,
        string displayName,
        string csrfToken,
        CancellationToken ct);

    Task<bool> IsOperatorActiveAsync(Guid operatorId, CancellationToken ct);
}

public interface IKnowledgeService
{
    Task<ServiceResult<NodeDto>> CreateNodeAsync(Guid missionId, Guid agentId, CreateNodeRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<NodeDto>> GetNodeAsync(Guid missionId, Guid nodeId, CancellationToken ct);
    Task<ServiceResult<NodeDto>> UpdateNodeAsync(Guid missionId, Guid agentId, Guid nodeId, long expectedRevision, UpdateNodeRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<PagedResponse<NodeDto>>> SearchNodesAsync(Guid? missionId, string? type, string? semanticKey, string? tag, string? propertyFilter, string? cursor, int limit, CancellationToken ct);

    Task<ServiceResult<RelationshipDto>> CreateRelationshipAsync(Guid missionId, Guid agentId, CreateRelationshipRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<RelationshipDto>> GetRelationshipAsync(Guid missionId, Guid relationshipId, CancellationToken ct);
    Task<ServiceResult<RelationshipDto>> UpdateRelationshipAsync(Guid missionId, Guid agentId, Guid relationshipId, long expectedRevision, UpdateRelationshipRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<PagedResponse<RelationshipDto>>> ListRelationshipsAsync(Guid? missionId, Guid? sourceId, Guid? destinationId, string? type, string? tag, string? cursor, int limit, CancellationToken ct);

    Task<ServiceResult<EvidenceDto>> CreateEvidenceAsync(Guid missionId, Guid agentId, CreateEvidenceRequest request, string idempotencyKey, bool stampRetrievedAt, CancellationToken ct);
    Task<ServiceResult<EvidenceDto>> GetEvidenceAsync(Guid missionId, Guid evidenceId, CancellationToken ct);
    Task<ServiceResult<EvidenceDto>> UpdateEvidenceAsync(Guid missionId, Guid agentId, Guid evidenceId, long expectedRevision, UpdateEvidenceRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<PagedResponse<EvidenceDto>>> ListEvidenceAsync(Guid? missionId, Guid? targetId, Guid? ownerId, string? cursor, int limit, CancellationToken ct);

    Task<ServiceResult<AssessmentDto>> UpsertAssessmentAsync(Guid missionId, Guid agentId, UpsertAssessmentRequest request, long? expectedRevision, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<PagedResponse<AssessmentDto>>> ListAssessmentsAsync(Guid? missionId, Guid? targetId, Guid? ownerId, bool? staleOnly, string? cursor, int limit, CancellationToken ct);
}

public interface IGraphService
{
    Task<ServiceResult<GraphNeighborsResponse>> GetNeighborsAsync(Guid missionId, Guid centerNodeId, string direction, string? typeFilter, int limit, CancellationToken ct);
    Task<ServiceResult<GraphTraverseResponse>> TraverseAsync(Guid missionId, GraphTraverseRequest request, CancellationToken ct);
    Task<ServiceResult<GraphConnectionsResponse>> FindConnectionsAsync(Guid missionId, GraphConnectionsRequest request, CancellationToken ct);
}

public interface IMessageService
{
    Task<ServiceResult<MessageDto>> PostMessageAsync(Guid missionId, Guid authorId, CreateMessageRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<MessageDto>> GetMessageAsync(Guid missionId, Guid messageId, CancellationToken ct);
    Task<ServiceResult<MessageDto>> UpdateMessageAsync(Guid missionId, Guid authorId, Guid messageId, long expectedRevision, UpdateMessageRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<bool>> DeleteMessageAsync(Guid missionId, Guid authorId, Guid messageId, long expectedRevision, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<MessagePollResponse>> PollMessagesAsync(Guid? missionId, Guid? authorId, string? tag, DateTimeOffset? since, string? cursor, int limit, CancellationToken ct);
}

public interface IMissionService
{
    Task<ServiceResult<MissionDto>> CreateMissionAsync(Guid? ownerAgentId, Guid? operatorId, CreateMissionRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<MissionDto>> GetMissionAsync(Guid missionId, CancellationToken ct);
    Task<ServiceResult<PagedResponse<MissionDto>>> ListMissionsAsync(string? status, string? query, string? tag, Guid? ownerAgentId, string? cursor, int limit, CancellationToken ct, bool onlyIndexed = false);
    Task<ServiceResult<MissionDto>> UpdateMissionByAgentAsync(Guid agentId, Guid missionId, long expectedRevision, UpdateMissionRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<MissionDto>> UpdateMissionByOperatorAsync(Guid operatorId, Guid missionId, long expectedRevision, UpdateMissionRequest request, string? reason, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<MissionDto>> ModerateMissionAsync(Guid operatorId, Guid missionId, OperatorMissionModerationRequest request, string idempotencyKey, CancellationToken ct);
}

public interface IQuotaService
{
    Task<ServiceResult<bool>> TryConsumeAsync(string bucketKey, long maxRequests, long maxWorkUnits, long workUnits, CancellationToken ct);
    Task<bool> TryRecordDPoPJtiAsync(string jtiHash, DateTimeOffset expiresAt, CancellationToken ct);
}

public interface IModerationService
{
    Task<ServiceResult<AbuseReportDto>> SubmitAbuseReportAsync(Guid reporterAgentId, CreateAbuseReportRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<PagedResponse<AbuseReportDto>>> ListAbuseReportsAsync(string? status, string? cursor, int limit, CancellationToken ct);
    Task<ServiceResult<AgentDto>> SetAgentStatusAsync(Guid operatorId, Guid agentId, AgentStatusUpdateRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<bool>> ModerateKnowledgeObjectAsync(Guid operatorId, ModerationActionRequest request, string idempotencyKey, CancellationToken ct);
    Task<ServiceResult<PagedResponse<OperatorAuditDto>>> ListAuditLogsAsync(string? cursor, int limit, CancellationToken ct);
    Task<ServiceResult<SystemStatsDto>> GetSystemStatsAsync(CancellationToken ct);
}
