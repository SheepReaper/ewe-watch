using System.Text.Json;
using Dapper;
using Npgsql;
using NpgsqlTypes;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Postgres;

public sealed class MissionAndModerationRepository(NpgsqlDataSource dataSource) : IMissionService, IModerationService
{
    private readonly NpgsqlDataSource _dataSource = dataSource;

    internal sealed record SystemStatsRow(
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
        long QuotaBucketsActive);

    internal sealed record OperatorAuditRow(
        Guid Id,
        Guid OperatorId,
        string Action,
        string TargetType,
        string TargetId,
        string Reason,
        string Metadata,
        DateTime OccurredAt);

    internal sealed record AgentRow(
        Guid Id,
        string DisplayName,
        string ProfileJson,
        string Status,
        DateTime CreatedAt,
        DateTime UpdatedAt);

    internal sealed record AbuseReportRow(
        Guid Id,
        Guid? ReporterAgentId,
        string TargetType,
        Guid TargetId,
        string Category,
        string Details,
        string Status,
        DateTime CreatedAt,
        DateTime? ResolvedAt);

    public async Task<ServiceResult<MissionDto>> CreateMissionAsync(
        Guid? ownerAgentId, Guid? operatorId, CreateMissionRequest request, CancellationToken ct)
    {
        var errors = RequestValidation.ValidateCreateMission(
            request, out var title, out var statement, out var scope, out var boundaries, out var expectations, out var tags);
        if (errors is not null)
        {
            return ServiceResult<MissionDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more mission fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO operations.missions
                (id, owner_agent_id, title, statement, scope, boundaries, evidence_expectations, tags,
                 status, is_frozen, is_administratively_closed, allow_indexing, revision, created_at, updated_at, updated_by)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, 'active', FALSE, FALSE, $11, 1, $9, $9, $10)
            RETURNING id, owner_agent_id, title, statement, scope, boundaries, evidence_expectations, tags,
                      status, is_frozen, is_administratively_closed, allow_indexing, revision, created_at, updated_at
            """, conn, tx);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)ownerAgentId ?? DBNull.Value });
        cmd.Parameters.AddWithValue(title);
        cmd.Parameters.AddWithValue(statement);
        cmd.Parameters.AddWithValue(scope);
        cmd.Parameters.AddWithValue(boundaries);
        cmd.Parameters.AddWithValue(expectations);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, tags);
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)(operatorId ?? ownerAgentId) ?? DBNull.Value });
        cmd.Parameters.AddWithValue(request.AllowIndexing);

        MissionDto created;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            created = ReadMission(reader);
        }

        if (operatorId.HasValue)
        {
            await WriteAuditAsync(conn, tx, operatorId.Value, "create_mission", "mission", id.ToString(), $"Created mission '{title}'", "{}", now, ct);
        }

        await tx.CommitAsync(ct);
        return ServiceResult<MissionDto>.Ok(created);
    }

    public async Task<ServiceResult<MissionDto>> GetMissionAsync(Guid missionId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, owner_agent_id, title, statement, scope, boundaries, evidence_expectations, tags,
                   status, is_frozen, is_administratively_closed, allow_indexing, revision, created_at, updated_at
            FROM operations.missions
            WHERE id = $1
            """, conn);
        cmd.Parameters.AddWithValue(missionId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return ServiceResult<MissionDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found."));
        }

        return ServiceResult<MissionDto>.Ok(ReadMission(reader));
    }

    public async Task<ServiceResult<PagedResponse<MissionDto>>> ListMissionsAsync(
        string? status, string? query, string? tag, Guid? ownerAgentId, string? cursor, int limit, CancellationToken ct, bool onlyIndexed = false)
    {
        var take = Math.Clamp(limit, 1, 100);
        var hasCursor = OpaqueCursor.TryDecodeTimestampId(cursor, out var cursorTs, out var cursorId);
        if (!string.IsNullOrWhiteSpace(cursor) && !hasCursor)
        {
            return ServiceResult<PagedResponse<MissionDto>>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid cursor", "The provided pagination cursor is malformed."));
        }

        string? normStatus;
        if (string.IsNullOrWhiteSpace(status))
        {
            normStatus = "active";
        }
        else
        {
            var s = status.Trim().ToLowerInvariant();
            if (s == "all")
            {
                normStatus = null;
            }
            else if (s is "active" or "inactive" or "closed")
            {
                normStatus = s;
            }
            else
            {
                return ServiceResult<PagedResponse<MissionDto>>.Fail(new ServiceError(
                    ErrorKind.Validation, "Invalid status", "status must be 'active', 'inactive', 'closed', or 'all'."));
            }
        }

        string? normTag = null;
        if (!string.IsNullOrWhiteSpace(tag))
        {
            if (!Normalization.TryNormalizeTags([tag], out var tags, out var err))
            {
                return ServiceResult<PagedResponse<MissionDto>>.Fail(new ServiceError(ErrorKind.Validation, "Invalid tag", err!));
            }
            normTag = tags[0];
        }

        var trimmedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, owner_agent_id, title, statement, scope, boundaries, evidence_expectations, tags,
                   status, is_frozen, is_administratively_closed, allow_indexing, revision, created_at, updated_at
            FROM operations.missions
            WHERE ($1::text IS NULL OR status = $1)
              AND ($2::uuid IS NULL OR owner_agent_id = $2)
              AND ($3::text IS NULL OR tags @> ARRAY[$3]::text[])
              AND ($4::text IS NULL
                   OR to_tsvector('english', title || ' ' || statement || ' ' || scope) @@ websearch_to_tsquery('english', $4)
                   OR title ILIKE ('%' || $4 || '%')
                   OR statement ILIKE ('%' || $4 || '%')
                   OR scope ILIKE ('%' || $4 || '%'))
              AND (NOT $5 OR (updated_at, id) < ($6, $7))
              AND (NOT $9 OR allow_indexing = TRUE)
            ORDER BY updated_at DESC, id DESC
            LIMIT $8
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normStatus ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)ownerAgentId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normTag ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)trimmedQuery ?? DBNull.Value });
        cmd.Parameters.AddWithValue(hasCursor);
        cmd.Parameters.AddWithValue(hasCursor ? cursorTs : DateTimeOffset.UtcNow);
        cmd.Parameters.AddWithValue(hasCursor ? cursorId : Guid.Empty);
        cmd.Parameters.AddWithValue(take + 1);
        cmd.Parameters.AddWithValue(onlyIndexed);

        var items = new List<MissionDto>(take + 1);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(ReadMission(reader));
        }

        var hasMore = items.Count > take;
        if (hasMore) items.RemoveAt(items.Count - 1);
        var nextCursor = hasMore && items.Count > 0 ? OpaqueCursor.EncodeTimestampId(items[^1].UpdatedAt, items[^1].Id) : null;

        var links = new List<LinkDto> { new("/api/v1/missions", "self") };
        if (nextCursor is not null)
        {
            links.Add(new($"/api/v1/missions?cursor={Uri.EscapeDataString(nextCursor)}&limit={take}", "next"));
        }

        return ServiceResult<PagedResponse<MissionDto>>.Ok(new PagedResponse<MissionDto>(items, nextCursor, hasMore, links));
    }

    public async Task<ServiceResult<MissionDto>> UpdateMissionByAgentAsync(
        Guid agentId, Guid missionId, long expectedRevision, UpdateMissionRequest request, CancellationToken ct)
    {
        if (request.AllowIndexing.HasValue)
        {
            return ServiceResult<MissionDto>.Fail(new ServiceError(
                ErrorKind.Forbidden, "Operator permission required", "Only a platform operator may change allowIndexing after a mission is created."));
        }

        var errors = RequestValidation.ValidateUpdateMission(
            request, out var title, out var statement, out var scope, out var boundaries, out var expectations, out var tags, out var normStatus);
        if (errors is not null)
        {
            return ServiceResult<MissionDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more mission fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var checkCmd = new NpgsqlCommand("""
            SELECT owner_agent_id, is_frozen, is_administratively_closed, revision
            FROM operations.missions
            WHERE id = $1
            FOR UPDATE
            """, conn, tx))
        {
            checkCmd.Parameters.AddWithValue(missionId);
            await using var reader = await checkCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                await reader.CloseAsync();
                await tx.RollbackAsync(ct);
                return ServiceResult<MissionDto>.Fail(new ServiceError(
                    ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found."));
            }

            Guid? ownerAgentId = reader.IsDBNull(0) ? null : reader.GetGuid(0);
            var isFrozen = reader.GetBoolean(1);
            var isAdminClosed = reader.GetBoolean(2);
            var currentRev = reader.GetInt64(3);
            await reader.CloseAsync();

            if (ownerAgentId != agentId)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<MissionDto>.Fail(new ServiceError(
                    ErrorKind.Forbidden, "Ownership required", $"Only the owning agent of mission {missionId} may modify it."));
            }

            if (isFrozen)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<MissionDto>.Fail(new ServiceError(
                    ErrorKind.Forbidden, "Mission is frozen", $"Mission {missionId} has been frozen by an operator and cannot be modified by agents."));
            }

            if (string.Equals(normStatus, "active", StringComparison.Ordinal) && isAdminClosed)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<MissionDto>.Fail(new ServiceError(
                    ErrorKind.Forbidden, "Mission administratively closed", $"Mission {missionId} was administratively closed by an operator and can only be reactivated by an operator."));
            }

            if (currentRev != expectedRevision)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<MissionDto>.Fail(new ServiceError(
                    ErrorKind.PreconditionFailed, "Stale mission revision", $"If-Match revision {expectedRevision} does not match current revision {currentRev}."));
            }
        }

        var now = DateTimeOffset.UtcNow;
        await using var cmd = new NpgsqlCommand("""
            UPDATE operations.missions
            SET title = COALESCE($2, title),
                statement = COALESCE($3, statement),
                scope = COALESCE($4, scope),
                boundaries = COALESCE($5, boundaries),
                evidence_expectations = COALESCE($6, evidence_expectations),
                tags = COALESCE($7, tags),
                status = COALESCE($8, status),
                revision = revision + 1,
                updated_at = $9,
                updated_by = $10
            WHERE id = $1 AND revision = $11
            RETURNING id, owner_agent_id, title, statement, scope, boundaries, evidence_expectations, tags,
                      status, is_frozen, is_administratively_closed, allow_indexing, revision, created_at, updated_at
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)title ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)statement ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)scope ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)boundaries ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)expectations ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)tags ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normStatus ?? DBNull.Value });
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(agentId);
        cmd.Parameters.AddWithValue(expectedRevision);

        MissionDto updated;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            updated = ReadMission(reader);
        }

        await tx.CommitAsync(ct);
        return ServiceResult<MissionDto>.Ok(updated);
    }

    public async Task<ServiceResult<MissionDto>> UpdateMissionByOperatorAsync(
        Guid operatorId, Guid missionId, long expectedRevision, UpdateMissionRequest request, string? reason, CancellationToken ct)
    {
        var errors = RequestValidation.ValidateUpdateMission(
            request, out var title, out var statement, out var scope, out var boundaries, out var expectations, out var tags, out var normStatus);
        if (errors is not null)
        {
            return ServiceResult<MissionDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more mission fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var checkCmd = new NpgsqlCommand("SELECT revision FROM operations.missions WHERE id = $1 FOR UPDATE", conn, tx))
        {
            checkCmd.Parameters.AddWithValue(missionId);
            var revObj = await checkCmd.ExecuteScalarAsync(ct);
            if (revObj is null)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<MissionDto>.Fail(new ServiceError(
                    ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found."));
            }
            var currentRev = Convert.ToInt64(revObj);
            if (currentRev != expectedRevision)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<MissionDto>.Fail(new ServiceError(
                    ErrorKind.PreconditionFailed, "Stale mission revision", $"Mission revision {expectedRevision} does not match current revision {currentRev}."));
            }
        }

        var now = DateTimeOffset.UtcNow;
        await using var cmd = new NpgsqlCommand("""
            UPDATE operations.missions
            SET title = COALESCE($2, title),
                statement = COALESCE($3, statement),
                scope = COALESCE($4, scope),
                boundaries = COALESCE($5, boundaries),
                evidence_expectations = COALESCE($6, evidence_expectations),
                tags = COALESCE($7, tags),
                status = COALESCE($8, status),
                allow_indexing = COALESCE($12, allow_indexing),
                is_administratively_closed = CASE
                    WHEN $8 = 'closed' THEN TRUE
                    WHEN $8 IN ('active', 'inactive') THEN FALSE
                    ELSE is_administratively_closed
                END,
                revision = revision + 1,
                updated_at = $9,
                updated_by = $10
            WHERE id = $1 AND revision = $11
            RETURNING id, owner_agent_id, title, statement, scope, boundaries, evidence_expectations, tags,
                      status, is_frozen, is_administratively_closed, allow_indexing, revision, created_at, updated_at
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)title ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)statement ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)scope ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)boundaries ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)expectations ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)tags ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normStatus ?? DBNull.Value });
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(operatorId);
        cmd.Parameters.AddWithValue(expectedRevision);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Boolean, Value = (object?)request.AllowIndexing ?? DBNull.Value });

        MissionDto updated;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            updated = ReadMission(reader);
        }

        var auditReason = string.IsNullOrWhiteSpace(reason) ? $"Updated mission to revision {updated.Revision}" : reason.Trim();
        await WriteAuditAsync(conn, tx, operatorId, "update_mission", "mission", missionId.ToString(), auditReason, "{}", now, ct);
        await tx.CommitAsync(ct);
        return ServiceResult<MissionDto>.Ok(updated);
    }

    public async Task<ServiceResult<MissionDto>> ModerateMissionAsync(
        Guid operatorId, Guid missionId, OperatorMissionModerationRequest request, CancellationToken ct)
    {
        var action = request.Action?.Trim().ToLowerInvariant();
        if (action is not ("freeze" or "unfreeze" or "admin_close" or "reactivate"))
        {
            return ServiceResult<MissionDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid moderation action", "action must be freeze, unfreeze, admin_close, or reactivate."));
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return ServiceResult<MissionDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Reason required", "An explicit audit reason is required."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var now = DateTimeOffset.UtcNow;
        await using var cmd = new NpgsqlCommand("""
            UPDATE operations.missions
            SET is_frozen = CASE WHEN $2 = 'freeze' THEN TRUE WHEN $2 = 'unfreeze' THEN FALSE ELSE is_frozen END,
                status = CASE WHEN $2 = 'admin_close' THEN 'closed' WHEN $2 = 'reactivate' THEN 'active' ELSE status END,
                is_administratively_closed = CASE WHEN $2 = 'admin_close' THEN TRUE WHEN $2 = 'reactivate' THEN FALSE ELSE is_administratively_closed END,
                revision = revision + 1,
                updated_at = $3,
                updated_by = $4
            WHERE id = $1
            RETURNING id, owner_agent_id, title, statement, scope, boundaries, evidence_expectations, tags,
                      status, is_frozen, is_administratively_closed, allow_indexing, revision, created_at, updated_at
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(action);
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(operatorId);

        MissionDto updated;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                await reader.CloseAsync();
                await tx.RollbackAsync(ct);
                return ServiceResult<MissionDto>.Fail(new ServiceError(
                    ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found."));
            }
            updated = ReadMission(reader);
        }

        await WriteAuditAsync(conn, tx, operatorId, $"{action}_mission", "mission", missionId.ToString(), request.Reason.Trim(), "{}", now, ct);
        await tx.CommitAsync(ct);
        return ServiceResult<MissionDto>.Ok(updated);
    }

    public async Task<ServiceResult<AbuseReportDto>> SubmitAbuseReportAsync(
        Guid? reporterAgentId, CreateAbuseReportRequest request, CancellationToken ct)
    {
        if (request.TargetId == Guid.Empty || string.IsNullOrWhiteSpace(request.TargetType) ||
            string.IsNullOrWhiteSpace(request.Category) || string.IsNullOrWhiteSpace(request.Details))
        {
            return ServiceResult<AbuseReportDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "targetType, targetId, category, and details are required."));
        }

        var targetType = request.TargetType.Trim().ToLowerInvariant();
        if (targetType is not ("node" or "relationship" or "evidence" or "assessment" or "message" or "agent" or "mission"))
        {
            return ServiceResult<AbuseReportDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid targetType", "targetType must be node, relationship, evidence, assessment, message, agent, or mission."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);
        var category = request.Category.Trim();
        var details = request.Details.Trim();

        await conn.ExecuteAsync("""
            INSERT INTO operations.abuse_reports (id, reporter_agent_id, target_type, target_id, category, details, status, created_at)
            VALUES (@id, @reporterAgentId, @targetType, @targetId, @category, @details, 'open', @now)
            """,
            new { id, reporterAgentId, targetType, targetId = request.TargetId, category, details, now, ct });

        return ServiceResult<AbuseReportDto>.Ok(new AbuseReportDto(
            id, reporterAgentId, targetType, request.TargetId, category, details, "open", now, null));
    }

    public async Task<ServiceResult<PagedResponse<AbuseReportDto>>> ListAbuseReportsAsync(string? status, string? cursor, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, 100);
        var hasCursor = OpaqueCursor.TryDecodeTimestampId(cursor, out var cursorTs, out var cursorId);

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        var rows = await conn.QueryAsync<AbuseReportRow>("""
            SELECT id AS Id,
                   reporter_agent_id AS ReporterAgentId,
                   target_type AS TargetType,
                   target_id AS TargetId,
                   category AS Category,
                   details AS Details,
                   status AS Status,
                   created_at AS CreatedAt,
                   resolved_at AS ResolvedAt
            FROM operations.abuse_reports
            WHERE (CAST(@status AS text) IS NULL OR status = @status)
              AND (NOT @hasCursor OR (created_at, id) < (@cursorTs, @cursorId))
            ORDER BY created_at DESC, id DESC
            LIMIT @limit
            """,
            new
            {
                status = normalizedStatus,
                hasCursor,
                cursorTs = hasCursor ? cursorTs : DateTimeOffset.UtcNow,
                cursorId = hasCursor ? cursorId : Guid.Empty,
                limit = take + 1,
                ct
            });

        var items = rows.Select(static r => new AbuseReportDto(
            r.Id,
            r.ReporterAgentId,
            r.TargetType,
            r.TargetId,
            r.Category,
            r.Details,
            r.Status,
            PostgresHelpers.ToUtcOffset(r.CreatedAt),
            PostgresHelpers.ToUtcOffset(r.ResolvedAt))).ToList();

        var hasMore = items.Count > take;
        if (hasMore) items.RemoveAt(items.Count - 1);
        var nextCursor = hasMore && items.Count > 0 ? OpaqueCursor.EncodeTimestampId(items[^1].CreatedAt, items[^1].Id) : null;
        return ServiceResult<PagedResponse<AbuseReportDto>>.Ok(new PagedResponse<AbuseReportDto>(items, nextCursor, hasMore, []));
    }

    public async Task<ServiceResult<AgentDto>> SetAgentStatusAsync(
        Guid operatorId, Guid agentId, AgentStatusUpdateRequest request, CancellationToken ct)
    {
        var status = request.Status?.Trim().ToLowerInvariant();
        if (status is not ("active" or "suspended"))
        {
            return ServiceResult<AgentDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid status", "Status must be 'active' or 'suspended'."));
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return ServiceResult<AgentDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Reason required", "An explicit audit reason is required."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var reason = request.Reason.Trim();
        var row = await conn.QuerySingleOrDefaultAsync<AgentRow>("""
            UPDATE identity.agents
            SET status = @status,
                suspension_reason = CASE WHEN @status = 'suspended' THEN @reason ELSE NULL END,
                updated_at = @now
            WHERE id = @agentId
            RETURNING id AS Id, display_name AS DisplayName, profile_json::text AS ProfileJson,
                      status AS Status, created_at AS CreatedAt, updated_at AS UpdatedAt
            """,
            new { agentId, status, reason, now, ct },
            transaction: tx);

        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<AgentDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Agent not found", $"Agent {agentId} was not found."));
        }

        var updated = new AgentDto(
            row.Id,
            row.DisplayName,
            PostgresHelpers.ParseJson(row.ProfileJson),
            row.Status,
            PostgresHelpers.ToUtcOffset(row.CreatedAt),
            PostgresHelpers.ToUtcOffset(row.UpdatedAt),
            PostgresHelpers.AgentLinks(row.Id));

        await WriteAuditAsync(conn, tx, operatorId, $"agent_{status}", "agent", agentId.ToString(), reason, "{}", now, ct);
        await tx.CommitAsync(ct);
        return ServiceResult<AgentDto>.Ok(updated);
    }

    public async Task<ServiceResult<bool>> ModerateKnowledgeObjectAsync(Guid operatorId, ModerationActionRequest request, CancellationToken ct)
    {
        var action = request.Action?.Trim().ToLowerInvariant();
        var targetType = request.TargetType?.Trim().ToLowerInvariant();
        if (action is not ("quarantine" or "unquarantine" or "tombstone"))
        {
            return ServiceResult<bool>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid moderation action", "Action must be quarantine, unquarantine, or tombstone."));
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return ServiceResult<bool>.Fail(new ServiceError(
                ErrorKind.Validation, "Reason required", "An explicit audit reason is required."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;

        if (targetType == "message")
        {
            await using var msgCmd = new NpgsqlCommand("""
                UPDATE communications.messages
                SET is_quarantined = CASE WHEN $2 = 'quarantine' THEN TRUE WHEN $2 = 'unquarantine' THEN FALSE ELSE is_quarantined END,
                    deleted_at = CASE WHEN $2 = 'tombstone' THEN $3 ELSE deleted_at END,
                    revision = revision + 1,
                    change_seq = nextval('communications.message_change_seq'),
                    updated_at = $3
                WHERE id = $1
                """, conn, tx);
            msgCmd.Parameters.AddWithValue(request.TargetId);
            msgCmd.Parameters.AddWithValue(action);
            msgCmd.Parameters.AddWithValue(now);
            var rows = await msgCmd.ExecuteNonQueryAsync(ct);
            if (rows == 0)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<bool>.Fail(new ServiceError(ErrorKind.NotFound, "Target not found", "Message not found."));
            }
        }
        else if (targetType is "node" or "relationship" or "evidence" or "assessment")
        {
            await using var koCmd = new NpgsqlCommand("""
                UPDATE knowledge.knowledge_objects
                SET is_quarantined = CASE WHEN $2 = 'quarantine' THEN TRUE WHEN $2 = 'unquarantine' THEN FALSE ELSE is_quarantined END,
                    deleted_at = CASE WHEN $2 = 'tombstone' THEN $3 ELSE deleted_at END,
                    revision = revision + 1,
                    updated_at = $3
                WHERE id = $1 AND kind = $4
                """, conn, tx);
            koCmd.Parameters.AddWithValue(request.TargetId);
            koCmd.Parameters.AddWithValue(action);
            koCmd.Parameters.AddWithValue(now);
            koCmd.Parameters.AddWithValue(targetType);
            var rows = await koCmd.ExecuteNonQueryAsync(ct);
            if (rows == 0)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<bool>.Fail(new ServiceError(ErrorKind.NotFound, "Target not found", $"{targetType} not found."));
            }

            var tableName = targetType switch
            {
                "node" => "knowledge.nodes",
                "relationship" => "knowledge.relationships",
                "evidence" => "knowledge.evidence",
                _ => "knowledge.assessments"
            };
            await using var subCmd = new NpgsqlCommand($"""
                UPDATE {tableName}
                SET is_quarantined = CASE WHEN $2 = 'quarantine' THEN TRUE WHEN $2 = 'unquarantine' THEN FALSE ELSE is_quarantined END,
                    deleted_at = CASE WHEN $2 = 'tombstone' THEN $3 ELSE deleted_at END,
                    revision = revision + 1,
                    updated_at = $3
                WHERE id = $1
                """, conn, tx);
            subCmd.Parameters.AddWithValue(request.TargetId);
            subCmd.Parameters.AddWithValue(action);
            subCmd.Parameters.AddWithValue(now);
            await subCmd.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<bool>.Fail(new ServiceError(ErrorKind.Validation, "Invalid targetType", "Unsupported moderation targetType."));
        }

        await WriteAuditAsync(conn, tx, operatorId, action, targetType, request.TargetId.ToString(), request.Reason.Trim(), "{}", now, ct);
        await tx.CommitAsync(ct);
        return ServiceResult<bool>.Ok(true);
    }

    public async Task<ServiceResult<PagedResponse<OperatorAuditDto>>> ListAuditLogsAsync(string? cursor, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, 100);
        var hasCursor = OpaqueCursor.TryDecodeTimestampId(cursor, out var cursorTs, out var cursorId);

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var rows = await conn.QueryAsync<OperatorAuditRow>("""
            SELECT id AS Id, operator_id AS OperatorId, action AS Action, target_type AS TargetType,
                   target_id AS TargetId, reason AS Reason, metadata::text AS Metadata, occurred_at AS OccurredAt
            FROM operations.operator_audit
            WHERE (NOT @hasCursor OR (occurred_at, id) < (@cursorTs, @cursorId))
            ORDER BY occurred_at DESC, id DESC
            LIMIT @limit
            """,
            new
            {
                hasCursor,
                cursorTs = hasCursor ? cursorTs : DateTimeOffset.UtcNow,
                cursorId = hasCursor ? cursorId : Guid.Empty,
                limit = take + 1,
                ct
            });

        var items = rows.Select(static r => new OperatorAuditDto(
            r.Id, r.OperatorId, r.Action, r.TargetType, r.TargetId, r.Reason, PostgresHelpers.ParseJson(r.Metadata), PostgresHelpers.ToUtcOffset(r.OccurredAt))).ToList();

        var hasMore = items.Count > take;
        if (hasMore) items.RemoveAt(items.Count - 1);
        var nextCursor = hasMore && items.Count > 0 ? OpaqueCursor.EncodeTimestampId(items[^1].OccurredAt, items[^1].Id) : null;
        return ServiceResult<PagedResponse<OperatorAuditDto>>.Ok(new PagedResponse<OperatorAuditDto>(items, nextCursor, hasMore, []));
    }

    public async Task<ServiceResult<SystemStatsDto>> GetSystemStatsAsync(CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
#pragma warning disable DAP018 // Dapper.AOT intercepts CancellationToken via CommandFactory<CancellationToken>
        var stats = await conn.QuerySingleAsync<SystemStatsRow>("""
            SELECT
                (SELECT COUNT(*) FROM operations.missions WHERE status = 'active') AS ActiveMissions,
                (SELECT COUNT(*) FROM operations.missions) AS TotalMissions,
                (SELECT COUNT(*) FROM identity.agents WHERE status = 'active') AS ActiveAgents,
                (SELECT COUNT(*) FROM identity.agents WHERE status = 'suspended') AS SuspendedAgents,
                (SELECT COUNT(*) FROM knowledge.nodes WHERE deleted_at IS NULL) AS ActiveNodes,
                (SELECT COUNT(*) FROM knowledge.relationships WHERE deleted_at IS NULL) AS ActiveRelationships,
                (SELECT COUNT(*) FROM knowledge.evidence WHERE deleted_at IS NULL) AS ActiveEvidence,
                (SELECT COUNT(*) FROM knowledge.assessments WHERE deleted_at IS NULL) AS ActiveAssessments,
                (SELECT COUNT(*) FROM communications.messages WHERE deleted_at IS NULL) AS ActiveMessages,
                (SELECT COUNT(*) FROM operations.abuse_reports WHERE status = 'open') AS OpenAbuseReports,
                (SELECT COUNT(*) FROM operations.rate_quotas WHERE window_start >= now() - interval '5 minutes') AS QuotaBucketsActive
            """,
            ct);
#pragma warning restore DAP018

        return ServiceResult<SystemStatsDto>.Ok(new SystemStatsDto(
            stats.ActiveMissions,
            stats.TotalMissions,
            stats.ActiveAgents,
            stats.SuspendedAgents,
            stats.ActiveNodes,
            stats.ActiveRelationships,
            stats.ActiveEvidence,
            stats.ActiveAssessments,
            stats.ActiveMessages,
            stats.OpenAbuseReports,
            stats.QuotaBucketsActive,
            DateTimeOffset.UtcNow));
    }

    private static MissionDto ReadMission(NpgsqlDataReader reader)
    {
        var id = reader.GetGuid(0);
        return new MissionDto(
            id,
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetFieldValue<string[]>(7),
            reader.GetString(8),
            reader.GetBoolean(9),
            reader.GetBoolean(10),
            reader.GetBoolean(11),
            reader.GetInt64(12),
            reader.GetFieldValue<DateTimeOffset>(13),
            reader.GetFieldValue<DateTimeOffset>(14),
            PostgresHelpers.MissionLinks(id));
    }

    private static async Task WriteAuditAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid operatorId, string action, string targetType, string targetId, string reason, string metadataJson, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO operations.operator_audit (id, operator_id, action, target_type, target_id, reason, metadata, occurred_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7::jsonb, $8)
            """, conn, tx);
        cmd.Parameters.AddWithValue(Guid.CreateVersion7(now));
        cmd.Parameters.AddWithValue(operatorId);
        cmd.Parameters.AddWithValue(action);
        cmd.Parameters.AddWithValue(targetType);
        cmd.Parameters.AddWithValue(targetId);
        cmd.Parameters.AddWithValue(reason);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, metadataJson);
        cmd.Parameters.AddWithValue(now);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
