using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Postgres;

public sealed class KnowledgeRepository(NpgsqlDataSource dataSource, CommunicationsOptions commOptions) : IKnowledgeService
{
    private readonly NpgsqlDataSource _dataSource = dataSource;
    private readonly CommunicationsOptions _commOptions = commOptions;

    public async Task<ServiceResult<NodeDto>> CreateNodeAsync(
        Guid missionId, Guid agentId, CreateNodeRequest request, CancellationToken ct)
    {
        var errors = RequestValidation.ValidateCreateNode(
            request, out var normalizedType, out var normalizedKey, out var propsJson, out var normalizedTags);
        if (errors is not null)
        {
            return ServiceResult<NodeDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more node fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<NodeDto>.Fail(mErr);
        }

        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);

        try
        {
            await InsertKnowledgeObjectAsync(conn, tx, id, missionId, "node", agentId, now, ct);

            await using var cmd = new NpgsqlCommand("""
                INSERT INTO knowledge.nodes (id, mission_id, kind, owner_id, type, semantic_key, properties, tags, revision, is_quarantined, created_at, updated_at)
                VALUES ($1, $2, 'node', $3, $4, $5, $6::jsonb, $7, 1, FALSE, $8, $8)
                """, conn, tx);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(missionId);
            cmd.Parameters.AddWithValue(agentId);
            cmd.Parameters.AddWithValue(normalizedType);
            cmd.Parameters.AddWithValue(normalizedKey);
            cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, propsJson);
            cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, normalizedTags);
            cmd.Parameters.AddWithValue(now);

            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);

            return ServiceResult<NodeDto>.Ok(new NodeDto(
                id,
                missionId,
                agentId,
                normalizedType,
                normalizedKey,
                PostgresHelpers.ParseJson(propsJson),
                normalizedTags,
                1,
                false,
                now,
                now,
                PostgresHelpers.NodeLinks(missionId, id)));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(ct);
            var existingId = await FindActiveNodeIdAsync(conn, missionId, normalizedType, normalizedKey, ct);
            var links = existingId.HasValue
                ? new[] { new LinkDto($"/api/v1/missions/{missionId}/nodes/{existingId.Value}", "existing-resource") }
                : null;
            return ServiceResult<NodeDto>.Fail(new ServiceError(
                ErrorKind.Conflict,
                "Node already exists",
                $"A node with type '{normalizedType}' and semanticKey '{normalizedKey}' already exists in mission {missionId}.",
                Links: links));
        }
    }

    public async Task<ServiceResult<NodeDto>> GetNodeAsync(Guid missionId, Guid nodeId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, owner_id, type, semantic_key, properties::text, tags, revision, is_quarantined, created_at, updated_at
            FROM knowledge.nodes
            WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            """, conn);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(nodeId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return ServiceResult<NodeDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Node not found", $"Node {nodeId} was not found in mission {missionId}."));
        }

        return ServiceResult<NodeDto>.Ok(ReadNode(reader));
    }

    public async Task<ServiceResult<NodeDto>> UpdateNodeAsync(
        Guid missionId, Guid agentId, Guid nodeId, long expectedRevision, UpdateNodeRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string? propsJson = null;
        if (request.Properties.HasValue && request.Properties.Value.ValueKind != JsonValueKind.Undefined)
        {
            if (!RequestValidation.TryValidateJsonObject(request.Properties, "properties", out var parsed, out var propErr))
            {
                errors["properties"] = [propErr!];
            }
            else
            {
                propsJson = parsed;
            }
        }

        string[]? tags = null;
        if (request.Tags is not null)
        {
            if (!Normalization.TryNormalizeTags(request.Tags, out var parsedTags, out var tagErr))
            {
                errors["tags"] = [tagErr!];
            }
            else
            {
                tags = parsedTags;
            }
        }

        if (errors.Count > 0)
        {
            return ServiceResult<NodeDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<NodeDto>.Fail(mErr);
        }

        var check = await CheckObjectOwnershipAndRevisionAsync(conn, tx, missionId, nodeId, "node", agentId, expectedRevision, ct);
        if (!check.IsSuccess)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<NodeDto>.Fail(check.Error!);
        }

        var now = DateTimeOffset.UtcNow;
        var newRevision = expectedRevision + 1;

        await using var cmd = new NpgsqlCommand("""
            UPDATE knowledge.nodes
            SET properties = COALESCE($3::jsonb, properties),
                tags = COALESCE($4, tags),
                revision = $5,
                updated_at = $6
            WHERE mission_id = $1 AND id = $2 AND revision = $7 AND deleted_at IS NULL
            RETURNING id, mission_id, owner_id, type, semantic_key, properties::text, tags, revision, is_quarantined, created_at, updated_at
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(nodeId);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = propsJson is null ? DBNull.Value : propsJson });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = tags is null ? DBNull.Value : tags });
        cmd.Parameters.AddWithValue(newRevision);
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(expectedRevision);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            await reader.CloseAsync();
            await tx.RollbackAsync(ct);
            return ServiceResult<NodeDto>.Fail(new ServiceError(
                ErrorKind.PreconditionFailed, "Stale revision", "Node was modified concurrently."));
        }

        var updated = ReadNode(reader);
        await reader.CloseAsync();

        await BumpKnowledgeObjectRevisionAsync(conn, tx, missionId, nodeId, newRevision, now, ct);
        await tx.CommitAsync(ct);
        return ServiceResult<NodeDto>.Ok(updated);
    }

    public async Task<ServiceResult<PagedResponse<NodeDto>>> SearchNodesAsync(
        Guid? missionId, string? type, string? semanticKey, string? tag, string? propertyFilter, string? cursor, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, _commOptions.MaxPageSize);
        var hasCursor = OpaqueCursor.TryDecodeTimestampId(cursor, out var cursorTs, out var cursorId);
        if (!string.IsNullOrWhiteSpace(cursor) && !hasCursor)
        {
            return ServiceResult<PagedResponse<NodeDto>>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid cursor", "The provided pagination cursor is malformed."));
        }

        string? normType = null;
        if (!string.IsNullOrWhiteSpace(type))
        {
            if (!Normalization.TryNormalizeType(type, out var t, out var err))
            {
                return ServiceResult<PagedResponse<NodeDto>>.Fail(new ServiceError(ErrorKind.Validation, "Invalid type", err!));
            }
            normType = t;
        }

        string? normKey = null;
        if (!string.IsNullOrWhiteSpace(semanticKey))
        {
            if (!Normalization.TryNormalizeSemanticKey(semanticKey, out var k, out var err))
            {
                return ServiceResult<PagedResponse<NodeDto>>.Fail(new ServiceError(ErrorKind.Validation, "Invalid semanticKey", err!));
            }
            normKey = k;
        }

        string? normTag = null;
        if (!string.IsNullOrWhiteSpace(tag))
        {
            if (!Normalization.TryNormalizeTags([tag], out var tags, out var err))
            {
                return ServiceResult<PagedResponse<NodeDto>>.Fail(new ServiceError(ErrorKind.Validation, "Invalid tag", err!));
            }
            normTag = tags[0];
        }

        string? propKey = null;
        string? propVal = null;
        if (!string.IsNullOrWhiteSpace(propertyFilter))
        {
            if (!RequestValidation.TryParsePropertyFilter(propertyFilter, out var k, out var v, out var err))
            {
                return ServiceResult<PagedResponse<NodeDto>>.Fail(new ServiceError(ErrorKind.Validation, "Invalid property filter", err!));
            }
            propKey = k;
            propVal = v;
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        if (missionId.HasValue && !await PostgresHelpers.MissionExistsAsync(conn, null, missionId.Value, ct))
        {
            return ServiceResult<PagedResponse<NodeDto>>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId.Value} was not found."));
        }

        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, owner_id, type, semantic_key, properties::text, tags, revision, is_quarantined, created_at, updated_at
            FROM knowledge.nodes
            WHERE deleted_at IS NULL
              AND ($1::uuid IS NULL OR mission_id = $1)
              AND ($2::text IS NULL OR type = $2)
              AND ($3::text IS NULL OR semantic_key = $3)
              AND ($4::text IS NULL OR tags @> ARRAY[$4]::text[])
              AND ($5::text IS NULL OR properties ->> $5 = $6)
              AND (NOT $7 OR (created_at, id) < ($8, $9))
            ORDER BY created_at DESC, id DESC
            LIMIT $10
            """, conn);

        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)missionId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normType ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normKey ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normTag ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)propKey ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)propVal ?? DBNull.Value });
        cmd.Parameters.AddWithValue(hasCursor);
        cmd.Parameters.AddWithValue(hasCursor ? cursorTs : DateTimeOffset.UtcNow);
        cmd.Parameters.AddWithValue(hasCursor ? cursorId : Guid.Empty);
        cmd.Parameters.AddWithValue(take + 1);

        var items = new List<NodeDto>(take + 1);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(ReadNode(reader));
        }

        var hasMore = items.Count > take;
        if (hasMore) items.RemoveAt(items.Count - 1);
        var nextCursor = hasMore && items.Count > 0 ? OpaqueCursor.EncodeTimestampId(items[^1].CreatedAt, items[^1].Id) : null;

        var basePath = missionId.HasValue ? $"/api/v1/missions/{missionId.Value}/nodes" : "/admin/graph";
        var links = new List<LinkDto> { new(basePath, "self") };
        if (nextCursor is not null)
        {
            links.Add(new($"{basePath}?cursor={Uri.EscapeDataString(nextCursor)}&limit={take}", "next"));
        }

        return ServiceResult<PagedResponse<NodeDto>>.Ok(new PagedResponse<NodeDto>(items, nextCursor, hasMore, links));
    }

    public async Task<ServiceResult<RelationshipDto>> CreateRelationshipAsync(
        Guid missionId, Guid agentId, CreateRelationshipRequest request, CancellationToken ct)
    {
        var errors = RequestValidation.ValidateCreateRelationship(
            request, out var normalizedType, out var propsJson, out var normalizedTags);
        if (errors is not null)
        {
            return ServiceResult<RelationshipDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more relationship fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<RelationshipDto>.Fail(mErr);
        }

        if (!await NodeExistsAsync(conn, tx, missionId, request.SourceId, ct) ||
            !await NodeExistsAsync(conn, tx, missionId, request.DestinationId, ct))
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<RelationshipDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Referenced node not found", $"Both sourceId and destinationId must reference active nodes in mission {missionId}."));
        }

        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);

        await InsertKnowledgeObjectAsync(conn, tx, id, missionId, "relationship", agentId, now, ct);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO knowledge.relationships
                (id, mission_id, kind, owner_id, source_id, destination_id, type, properties, tags, revision, is_quarantined, created_at, updated_at)
            VALUES ($1, $2, 'relationship', $3, $4, $5, $6, $7::jsonb, $8, 1, FALSE, $9, $9)
            """, conn, tx);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(agentId);
        cmd.Parameters.AddWithValue(request.SourceId);
        cmd.Parameters.AddWithValue(request.DestinationId);
        cmd.Parameters.AddWithValue(normalizedType);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, propsJson);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, normalizedTags);
        cmd.Parameters.AddWithValue(now);

        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);

        return ServiceResult<RelationshipDto>.Ok(new RelationshipDto(
            id,
            missionId,
            agentId,
            request.SourceId,
            request.DestinationId,
            normalizedType,
            PostgresHelpers.ParseJson(propsJson),
            normalizedTags,
            1,
            false,
            now,
            now,
            PostgresHelpers.RelationshipLinks(missionId, id, request.SourceId, request.DestinationId)));
    }

    public async Task<ServiceResult<RelationshipDto>> GetRelationshipAsync(Guid missionId, Guid relationshipId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, owner_id, source_id, destination_id, type, properties::text, tags, revision, is_quarantined, created_at, updated_at
            FROM knowledge.relationships
            WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            """, conn);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(relationshipId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return ServiceResult<RelationshipDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Relationship not found", $"Relationship {relationshipId} was not found in mission {missionId}."));
        }

        return ServiceResult<RelationshipDto>.Ok(ReadRelationship(reader));
    }

    public async Task<ServiceResult<RelationshipDto>> UpdateRelationshipAsync(
        Guid missionId, Guid agentId, Guid relationshipId, long expectedRevision, UpdateRelationshipRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string? propsJson = null;
        if (request.Properties.HasValue && request.Properties.Value.ValueKind != JsonValueKind.Undefined)
        {
            if (!RequestValidation.TryValidateJsonObject(request.Properties, "properties", out var parsed, out var propErr))
            {
                errors["properties"] = [propErr!];
            }
            else
            {
                propsJson = parsed;
            }
        }

        string[]? tags = null;
        if (request.Tags is not null)
        {
            if (!Normalization.TryNormalizeTags(request.Tags, out var parsedTags, out var tagErr))
            {
                errors["tags"] = [tagErr!];
            }
            else
            {
                tags = parsedTags;
            }
        }

        if (errors.Count > 0)
        {
            return ServiceResult<RelationshipDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<RelationshipDto>.Fail(mErr);
        }

        var check = await CheckObjectOwnershipAndRevisionAsync(conn, tx, missionId, relationshipId, "relationship", agentId, expectedRevision, ct);
        if (!check.IsSuccess)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<RelationshipDto>.Fail(check.Error!);
        }

        var now = DateTimeOffset.UtcNow;
        var newRevision = expectedRevision + 1;

        await using var cmd = new NpgsqlCommand("""
            UPDATE knowledge.relationships
            SET properties = COALESCE($3::jsonb, properties),
                tags = COALESCE($4, tags),
                revision = $5,
                updated_at = $6
            WHERE mission_id = $1 AND id = $2 AND revision = $7 AND deleted_at IS NULL
            RETURNING id, mission_id, owner_id, source_id, destination_id, type, properties::text, tags, revision, is_quarantined, created_at, updated_at
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(relationshipId);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = propsJson is null ? DBNull.Value : propsJson });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = tags is null ? DBNull.Value : tags });
        cmd.Parameters.AddWithValue(newRevision);
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(expectedRevision);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            await reader.CloseAsync();
            await tx.RollbackAsync(ct);
            return ServiceResult<RelationshipDto>.Fail(new ServiceError(
                ErrorKind.PreconditionFailed, "Stale revision", "Relationship was modified concurrently."));
        }

        var updated = ReadRelationship(reader);
        await reader.CloseAsync();
        await BumpKnowledgeObjectRevisionAsync(conn, tx, missionId, relationshipId, newRevision, now, ct);
        await tx.CommitAsync(ct);
        return ServiceResult<RelationshipDto>.Ok(updated);
    }

    public async Task<ServiceResult<PagedResponse<RelationshipDto>>> ListRelationshipsAsync(
        Guid? missionId, Guid? sourceId, Guid? destinationId, string? type, string? tag, string? cursor, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, _commOptions.MaxPageSize);
        var hasCursor = OpaqueCursor.TryDecodeTimestampId(cursor, out var cursorTs, out var cursorId);
        if (!string.IsNullOrWhiteSpace(cursor) && !hasCursor)
        {
            return ServiceResult<PagedResponse<RelationshipDto>>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid cursor", "The provided pagination cursor is malformed."));
        }

        string? normType = null;
        if (!string.IsNullOrWhiteSpace(type))
        {
            if (!Normalization.TryNormalizeType(type, out var t, out var err))
            {
                return ServiceResult<PagedResponse<RelationshipDto>>.Fail(new ServiceError(ErrorKind.Validation, "Invalid type", err!));
            }
            normType = t;
        }

        string? normTag = null;
        if (!string.IsNullOrWhiteSpace(tag))
        {
            if (!Normalization.TryNormalizeTags([tag], out var tags, out var err))
            {
                return ServiceResult<PagedResponse<RelationshipDto>>.Fail(new ServiceError(ErrorKind.Validation, "Invalid tag", err!));
            }
            normTag = tags[0];
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        if (missionId.HasValue && !await PostgresHelpers.MissionExistsAsync(conn, null, missionId.Value, ct))
        {
            return ServiceResult<PagedResponse<RelationshipDto>>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId.Value} was not found."));
        }

        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, owner_id, source_id, destination_id, type, properties::text, tags, revision, is_quarantined, created_at, updated_at
            FROM knowledge.relationships
            WHERE deleted_at IS NULL
              AND ($1::uuid IS NULL OR mission_id = $1)
              AND ($2::uuid IS NULL OR source_id = $2)
              AND ($3::uuid IS NULL OR destination_id = $3)
              AND ($4::text IS NULL OR type = $4)
              AND ($5::text IS NULL OR tags @> ARRAY[$5]::text[])
              AND (NOT $6 OR (created_at, id) < ($7, $8))
            ORDER BY created_at DESC, id DESC
            LIMIT $9
            """, conn);

        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)missionId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)sourceId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)destinationId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normType ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normTag ?? DBNull.Value });
        cmd.Parameters.AddWithValue(hasCursor);
        cmd.Parameters.AddWithValue(hasCursor ? cursorTs : DateTimeOffset.UtcNow);
        cmd.Parameters.AddWithValue(hasCursor ? cursorId : Guid.Empty);
        cmd.Parameters.AddWithValue(take + 1);

        var items = new List<RelationshipDto>(take + 1);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(ReadRelationship(reader));
        }

        var hasMore = items.Count > take;
        if (hasMore) items.RemoveAt(items.Count - 1);
        var nextCursor = hasMore && items.Count > 0 ? OpaqueCursor.EncodeTimestampId(items[^1].CreatedAt, items[^1].Id) : null;

        var basePath = missionId.HasValue ? $"/api/v1/missions/{missionId.Value}/relationships" : "/admin/graph";
        var links = new List<LinkDto> { new(basePath, "self") };
        if (nextCursor is not null)
        {
            links.Add(new($"{basePath}?cursor={Uri.EscapeDataString(nextCursor)}&limit={take}", "next"));
        }

        return ServiceResult<PagedResponse<RelationshipDto>>.Ok(new PagedResponse<RelationshipDto>(items, nextCursor, hasMore, links));
    }

    public async Task<ServiceResult<EvidenceDto>> CreateEvidenceAsync(
        Guid missionId, Guid agentId, CreateEvidenceRequest request, CancellationToken ct)
    {
        var errors = RequestValidation.ValidateCreateEvidence(request, out var normUri, out var summary, out var provenanceJson);
        if (errors is not null)
        {
            return ServiceResult<EvidenceDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more evidence fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<EvidenceDto>.Fail(mErr);
        }

        if (!await KnowledgeObjectExistsAsync(conn, tx, missionId, request.TargetId, ct))
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<EvidenceDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Target not found", $"Target knowledge object {request.TargetId} was not found in mission {missionId}."));
        }

        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);

        await InsertKnowledgeObjectAsync(conn, tx, id, missionId, "evidence", agentId, now, ct);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO knowledge.evidence
                (id, mission_id, kind, owner_id, target_id, source_uri, observed_at, retrieved_at, summary, provenance, revision, is_quarantined, created_at, updated_at)
            VALUES ($1, $2, 'evidence', $3, $4, $5, $6, $7, $8, $9::jsonb, 1, FALSE, $10, $10)
            """, conn, tx);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(agentId);
        cmd.Parameters.AddWithValue(request.TargetId);
        cmd.Parameters.AddWithValue(normUri);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)request.ObservedAt ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)request.RetrievedAt ?? DBNull.Value });
        cmd.Parameters.AddWithValue(summary);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, provenanceJson);
        cmd.Parameters.AddWithValue(now);

        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);

        return ServiceResult<EvidenceDto>.Ok(new EvidenceDto(
            id,
            missionId,
            agentId,
            request.TargetId,
            normUri,
            request.ObservedAt,
            request.RetrievedAt,
            summary,
            PostgresHelpers.ParseJson(provenanceJson),
            1,
            false,
            now,
            now,
            PostgresHelpers.EvidenceLinks(missionId, id, request.TargetId)));
    }

    public async Task<ServiceResult<EvidenceDto>> GetEvidenceAsync(Guid missionId, Guid evidenceId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, owner_id, target_id, source_uri, observed_at, retrieved_at, summary, provenance::text, revision, is_quarantined, created_at, updated_at
            FROM knowledge.evidence
            WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            """, conn);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(evidenceId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return ServiceResult<EvidenceDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Evidence not found", $"Evidence {evidenceId} was not found in mission {missionId}."));
        }

        return ServiceResult<EvidenceDto>.Ok(ReadEvidence(reader));
    }

    public async Task<ServiceResult<EvidenceDto>> UpdateEvidenceAsync(
        Guid missionId, Guid agentId, Guid evidenceId, long expectedRevision, UpdateEvidenceRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string? normUri = null;
        if (request.SourceUri is not null)
        {
            if (!Normalization.TryValidateSourceUri(request.SourceUri, out var parsedUri, out var uriErr))
            {
                errors["sourceUri"] = [uriErr!];
            }
            else
            {
                normUri = parsedUri;
            }
        }

        string? summary = null;
        if (request.Summary is not null)
        {
            summary = request.Summary.Trim();
            if (summary.Length is 0 or > RequestValidation.MaxSummaryLength)
            {
                errors["summary"] = [$"summary must be between 1 and {RequestValidation.MaxSummaryLength} characters."];
            }
        }

        string? provJson = null;
        if (request.Provenance.HasValue && request.Provenance.Value.ValueKind != JsonValueKind.Undefined)
        {
            if (!RequestValidation.TryValidateJsonObject(request.Provenance, "provenance", out var parsedProv, out var provErr))
            {
                errors["provenance"] = [provErr!];
            }
            else
            {
                provJson = parsedProv;
            }
        }

        if (errors.Count > 0)
        {
            return ServiceResult<EvidenceDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more evidence fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<EvidenceDto>.Fail(mErr);
        }

        var check = await CheckObjectOwnershipAndRevisionAsync(conn, tx, missionId, evidenceId, "evidence", agentId, expectedRevision, ct);
        if (!check.IsSuccess)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<EvidenceDto>.Fail(check.Error!);
        }

        var now = DateTimeOffset.UtcNow;
        var newRevision = expectedRevision + 1;

        await using var cmd = new NpgsqlCommand("""
            UPDATE knowledge.evidence
            SET source_uri = COALESCE($3, source_uri),
                observed_at = COALESCE($4, observed_at),
                retrieved_at = COALESCE($5, retrieved_at),
                summary = COALESCE($6, summary),
                provenance = COALESCE($7::jsonb, provenance),
                revision = $8,
                updated_at = $9
            WHERE mission_id = $1 AND id = $2 AND revision = $10 AND deleted_at IS NULL
            RETURNING id, mission_id, owner_id, target_id, source_uri, observed_at, retrieved_at, summary, provenance::text, revision, is_quarantined, created_at, updated_at
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(evidenceId);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normUri ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)request.ObservedAt ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)request.RetrievedAt ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)summary ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = (object?)provJson ?? DBNull.Value });
        cmd.Parameters.AddWithValue(newRevision);
        cmd.Parameters.AddWithValue(now);
        cmd.Parameters.AddWithValue(expectedRevision);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            await reader.CloseAsync();
            await tx.RollbackAsync(ct);
            return ServiceResult<EvidenceDto>.Fail(new ServiceError(
                ErrorKind.PreconditionFailed, "Stale revision", "Evidence was modified concurrently."));
        }

        var updated = ReadEvidence(reader);
        await reader.CloseAsync();
        await BumpKnowledgeObjectRevisionAsync(conn, tx, missionId, evidenceId, newRevision, now, ct);
        await tx.CommitAsync(ct);
        return ServiceResult<EvidenceDto>.Ok(updated);
    }

    public async Task<ServiceResult<PagedResponse<EvidenceDto>>> ListEvidenceAsync(
        Guid? missionId, Guid? targetId, Guid? ownerId, string? cursor, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, _commOptions.MaxPageSize);
        var hasCursor = OpaqueCursor.TryDecodeTimestampId(cursor, out var cursorTs, out var cursorId);
        if (!string.IsNullOrWhiteSpace(cursor) && !hasCursor)
        {
            return ServiceResult<PagedResponse<EvidenceDto>>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid cursor", "The provided pagination cursor is malformed."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        if (missionId.HasValue && !await PostgresHelpers.MissionExistsAsync(conn, null, missionId.Value, ct))
        {
            return ServiceResult<PagedResponse<EvidenceDto>>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId.Value} was not found."));
        }

        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, owner_id, target_id, source_uri, observed_at, retrieved_at, summary, provenance::text, revision, is_quarantined, created_at, updated_at
            FROM knowledge.evidence
            WHERE deleted_at IS NULL
              AND ($1::uuid IS NULL OR mission_id = $1)
              AND ($2::uuid IS NULL OR target_id = $2)
              AND ($3::uuid IS NULL OR owner_id = $3)
              AND (NOT $4 OR (created_at, id) < ($5, $6))
            ORDER BY created_at DESC, id DESC
            LIMIT $7
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)missionId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)targetId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)ownerId ?? DBNull.Value });
        cmd.Parameters.AddWithValue(hasCursor);
        cmd.Parameters.AddWithValue(hasCursor ? cursorTs : DateTimeOffset.UtcNow);
        cmd.Parameters.AddWithValue(hasCursor ? cursorId : Guid.Empty);
        cmd.Parameters.AddWithValue(take + 1);

        var items = new List<EvidenceDto>(take + 1);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(ReadEvidence(reader));
        }

        var hasMore = items.Count > take;
        if (hasMore) items.RemoveAt(items.Count - 1);
        var nextCursor = hasMore && items.Count > 0 ? OpaqueCursor.EncodeTimestampId(items[^1].CreatedAt, items[^1].Id) : null;

        var basePath = missionId.HasValue ? $"/api/v1/missions/{missionId.Value}/evidence" : "/admin/evidence";
        var links = new List<LinkDto> { new(basePath, "self") };
        if (nextCursor is not null)
        {
            links.Add(new($"{basePath}?cursor={Uri.EscapeDataString(nextCursor)}&limit={take}", "next"));
        }

        return ServiceResult<PagedResponse<EvidenceDto>>.Ok(new PagedResponse<EvidenceDto>(items, nextCursor, hasMore, links));
    }

    public async Task<ServiceResult<AssessmentDto>> UpsertAssessmentAsync(
        Guid missionId, Guid agentId, UpsertAssessmentRequest request, long? expectedRevision, CancellationToken ct)
    {
        var errors = RequestValidation.ValidateUpsertAssessment(request, out var reasoning);
        if (errors is not null)
        {
            return ServiceResult<AssessmentDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more assessment fields are invalid.", errors));
        }

        var evidenceIds = (request.EvidenceIds ?? []).Distinct().ToArray();

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<AssessmentDto>.Fail(mErr);
        }

        long currentTargetRevision;
        await using (var targetCmd = new NpgsqlCommand("""
            SELECT revision
            FROM knowledge.knowledge_objects
            WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            """, conn, tx))
        {
            targetCmd.Parameters.AddWithValue(missionId);
            targetCmd.Parameters.AddWithValue(request.TargetId);
            var revObj = await targetCmd.ExecuteScalarAsync(ct);
            if (revObj is null)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<AssessmentDto>.Fail(new ServiceError(
                    ErrorKind.NotFound, "Target not found", $"Target knowledge object {request.TargetId} was not found in mission {missionId}."));
            }
            currentTargetRevision = Convert.ToInt64(revObj);
        }

        if (evidenceIds.Length > 0)
        {
            await using var evCheckCmd = new NpgsqlCommand("""
                SELECT COUNT(*)
                FROM knowledge.evidence
                WHERE mission_id = $1 AND id = ANY($2) AND deleted_at IS NULL
                """, conn, tx);
            evCheckCmd.Parameters.AddWithValue(missionId);
            evCheckCmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, evidenceIds);
            var validCount = Convert.ToInt64(await evCheckCmd.ExecuteScalarAsync(ct));
            if (validCount != evidenceIds.Length)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<AssessmentDto>.Fail(new ServiceError(
                    ErrorKind.Validation, "Invalid evidence references", $"One or more evidenceIds do not reference active evidence in mission {missionId}."));
            }
        }

        Guid? existingId = null;
        long existingRevision = 0;
        DateTimeOffset existingCreatedAt = default;
        await using (var existingCmd = new NpgsqlCommand("""
            SELECT id, revision, created_at
            FROM knowledge.assessments
            WHERE mission_id = $1 AND owner_id = $2 AND target_id = $3 AND deleted_at IS NULL
            FOR UPDATE
            """, conn, tx))
        {
            existingCmd.Parameters.AddWithValue(missionId);
            existingCmd.Parameters.AddWithValue(agentId);
            existingCmd.Parameters.AddWithValue(request.TargetId);
            await using var reader = await existingCmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                existingId = reader.GetGuid(0);
                existingRevision = reader.GetInt64(1);
                existingCreatedAt = reader.GetFieldValue<DateTimeOffset>(2);
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (existingId.HasValue)
        {
            if (expectedRevision.HasValue && expectedRevision.Value != existingRevision)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<AssessmentDto>.Fail(new ServiceError(
                    ErrorKind.PreconditionFailed,
                    "Stale revision",
                    $"If-Match revision {expectedRevision.Value} does not match current assessment revision {existingRevision}."));
            }

            if (!expectedRevision.HasValue)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<AssessmentDto>.Fail(new ServiceError(
                    ErrorKind.PreconditionFailed,
                    "If-Match required",
                    $"Updating an existing assessment requires If-Match header matching revision {existingRevision}."));
            }

            var newRevision = existingRevision + 1;
            await using var updateCmd = new NpgsqlCommand("""
                UPDATE knowledge.assessments
                SET target_revision = $3,
                    value = $4,
                    reasoning = $5,
                    revision = $6,
                    updated_at = $7
                WHERE mission_id = $1 AND id = $2
                """, conn, tx);
            updateCmd.Parameters.AddWithValue(missionId);
            updateCmd.Parameters.AddWithValue(existingId.Value);
            updateCmd.Parameters.AddWithValue(currentTargetRevision);
            updateCmd.Parameters.AddWithValue(request.Value);
            updateCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)reasoning ?? DBNull.Value });
            updateCmd.Parameters.AddWithValue(newRevision);
            updateCmd.Parameters.AddWithValue(now);
            await updateCmd.ExecuteNonQueryAsync(ct);

            await BumpKnowledgeObjectRevisionAsync(conn, tx, missionId, existingId.Value, newRevision, now, ct);

            await using (var delEvCmd = new NpgsqlCommand("DELETE FROM knowledge.assessment_evidence WHERE assessment_id = $1", conn, tx))
            {
                delEvCmd.Parameters.AddWithValue(existingId.Value);
                await delEvCmd.ExecuteNonQueryAsync(ct);
            }

            await InsertAssessmentEvidenceAsync(conn, tx, existingId.Value, evidenceIds, ct);
            await tx.CommitAsync(ct);

            return ServiceResult<AssessmentDto>.Ok(new AssessmentDto(
                existingId.Value,
                missionId,
                agentId,
                request.TargetId,
                currentTargetRevision,
                currentTargetRevision,
                false,
                request.Value,
                reasoning,
                evidenceIds,
                newRevision,
                false,
                existingCreatedAt,
                now,
                PostgresHelpers.AssessmentLinks(missionId, existingId.Value, request.TargetId)));
        }

        var id = Guid.CreateVersion7(now);
        await InsertKnowledgeObjectAsync(conn, tx, id, missionId, "assessment", agentId, now, ct);

        await using (var insertCmd = new NpgsqlCommand("""
            INSERT INTO knowledge.assessments
                (id, mission_id, kind, owner_id, target_id, target_revision, value, reasoning, revision, is_quarantined, created_at, updated_at)
            VALUES ($1, $2, 'assessment', $3, $4, $5, $6, $7, 1, FALSE, $8, $8)
            """, conn, tx))
        {
            insertCmd.Parameters.AddWithValue(id);
            insertCmd.Parameters.AddWithValue(missionId);
            insertCmd.Parameters.AddWithValue(agentId);
            insertCmd.Parameters.AddWithValue(request.TargetId);
            insertCmd.Parameters.AddWithValue(currentTargetRevision);
            insertCmd.Parameters.AddWithValue(request.Value);
            insertCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)reasoning ?? DBNull.Value });
            insertCmd.Parameters.AddWithValue(now);
            await insertCmd.ExecuteNonQueryAsync(ct);
        }

        await InsertAssessmentEvidenceAsync(conn, tx, id, evidenceIds, ct);
        await tx.CommitAsync(ct);

        return ServiceResult<AssessmentDto>.Ok(new AssessmentDto(
            id,
            missionId,
            agentId,
            request.TargetId,
            currentTargetRevision,
            currentTargetRevision,
            false,
            request.Value,
            reasoning,
            evidenceIds,
            1,
            false,
            now,
            now,
            PostgresHelpers.AssessmentLinks(missionId, id, request.TargetId)));
    }

    public async Task<ServiceResult<PagedResponse<AssessmentDto>>> ListAssessmentsAsync(
        Guid? missionId, Guid? targetId, Guid? ownerId, bool? staleOnly, string? cursor, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, _commOptions.MaxPageSize);
        var hasCursor = OpaqueCursor.TryDecodeTimestampId(cursor, out var cursorTs, out var cursorId);
        if (!string.IsNullOrWhiteSpace(cursor) && !hasCursor)
        {
            return ServiceResult<PagedResponse<AssessmentDto>>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid cursor", "The provided pagination cursor is malformed."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        if (missionId.HasValue && !await PostgresHelpers.MissionExistsAsync(conn, null, missionId.Value, ct))
        {
            return ServiceResult<PagedResponse<AssessmentDto>>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId.Value} was not found."));
        }

        await using var cmd = new NpgsqlCommand("""
            SELECT a.id, a.mission_id, a.owner_id, a.target_id, a.target_revision, ko.revision AS current_target_revision,
                   (ko.revision > a.target_revision) AS is_stale,
                   a.value, a.reasoning, a.revision, a.is_quarantined, a.created_at, a.updated_at
            FROM knowledge.assessments a
            JOIN knowledge.knowledge_objects ko ON ko.mission_id = a.mission_id AND ko.id = a.target_id
            WHERE a.deleted_at IS NULL
              AND ($1::uuid IS NULL OR a.mission_id = $1)
              AND ($2::uuid IS NULL OR a.target_id = $2)
              AND ($3::uuid IS NULL OR a.owner_id = $3)
              AND ($4::boolean IS NULL OR (ko.revision > a.target_revision) = $4)
              AND (NOT $5 OR (a.updated_at, a.id) < ($6, $7))
            ORDER BY a.updated_at DESC, a.id DESC
            LIMIT $8
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)missionId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)targetId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)ownerId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Boolean, Value = (object?)staleOnly ?? DBNull.Value });
        cmd.Parameters.AddWithValue(hasCursor);
        cmd.Parameters.AddWithValue(hasCursor ? cursorTs : DateTimeOffset.UtcNow);
        cmd.Parameters.AddWithValue(hasCursor ? cursorId : Guid.Empty);
        cmd.Parameters.AddWithValue(take + 1);

        var rawList = new List<(Guid Id, Guid MissionId, Guid OwnerId, Guid TargetId, long TargetRev, long CurrentTargetRev, bool IsStale, double Value, string? Reasoning, long Revision, bool IsQuarantined, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)>(take + 1);
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rawList.Add((
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetGuid(2),
                    reader.GetGuid(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetBoolean(6),
                    reader.GetDouble(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.GetInt64(9),
                    reader.GetBoolean(10),
                    reader.GetFieldValue<DateTimeOffset>(11),
                    reader.GetFieldValue<DateTimeOffset>(12)));
            }
        }

        var hasMore = rawList.Count > take;
        if (hasMore) rawList.RemoveAt(rawList.Count - 1);

        var evidenceByAssessment = new Dictionary<Guid, List<Guid>>();
        if (rawList.Count > 0)
        {
            var ids = rawList.Select(x => x.Id).ToArray();
            await using var evCmd = new NpgsqlCommand("""
                SELECT assessment_id, evidence_id
                FROM knowledge.assessment_evidence
                WHERE assessment_id = ANY($1)
                """, conn);
            evCmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
            await using var evReader = await evCmd.ExecuteReaderAsync(ct);
            while (await evReader.ReadAsync(ct))
            {
                var aid = evReader.GetGuid(0);
                var eid = evReader.GetGuid(1);
                if (!evidenceByAssessment.TryGetValue(aid, out var list))
                {
                    list = [];
                    evidenceByAssessment[aid] = list;
                }
                list.Add(eid);
            }
        }

        var items = rawList.Select(r => new AssessmentDto(
            r.Id,
            r.MissionId,
            r.OwnerId,
            r.TargetId,
            r.TargetRev,
            r.CurrentTargetRev,
            r.IsStale,
            r.Value,
            r.Reasoning,
            evidenceByAssessment.TryGetValue(r.Id, out var evs) ? evs : [],
            r.Revision,
            r.IsQuarantined,
            r.CreatedAt,
            r.UpdatedAt,
            PostgresHelpers.AssessmentLinks(r.MissionId, r.Id, r.TargetId))).ToList();

        var nextCursor = hasMore && items.Count > 0 ? OpaqueCursor.EncodeTimestampId(items[^1].UpdatedAt, items[^1].Id) : null;
        var basePath = missionId.HasValue ? $"/api/v1/missions/{missionId.Value}/assessments" : "/admin/evidence";
        var links = new List<LinkDto> { new(basePath, "self") };
        if (nextCursor is not null)
        {
            links.Add(new($"{basePath}?cursor={Uri.EscapeDataString(nextCursor)}&limit={take}", "next"));
        }

        return ServiceResult<PagedResponse<AssessmentDto>>.Ok(new PagedResponse<AssessmentDto>(items, nextCursor, hasMore, links));
    }

    private static async Task InsertKnowledgeObjectAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid missionId, string kind, Guid ownerId, DateTimeOffset now, CancellationToken ct)
    {
        await using var koCmd = new NpgsqlCommand("""
            INSERT INTO knowledge.knowledge_objects (id, mission_id, kind, owner_id, revision, is_quarantined, created_at, updated_at)
            VALUES ($1, $2, $3, $4, 1, FALSE, $5, $5)
            """, conn, tx);
        koCmd.Parameters.AddWithValue(id);
        koCmd.Parameters.AddWithValue(missionId);
        koCmd.Parameters.AddWithValue(kind);
        koCmd.Parameters.AddWithValue(ownerId);
        koCmd.Parameters.AddWithValue(now);
        await koCmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task BumpKnowledgeObjectRevisionAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid missionId, Guid id, long newRevision, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            UPDATE knowledge.knowledge_objects
            SET revision = $3, updated_at = $4
            WHERE mission_id = $1 AND id = $2
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(newRevision);
        cmd.Parameters.AddWithValue(now);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<ServiceResult<bool>> CheckObjectOwnershipAndRevisionAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid missionId, Guid id, string kind, Guid agentId, long expectedRevision, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT owner_id, revision
            FROM knowledge.knowledge_objects
            WHERE mission_id = $1 AND id = $2 AND kind = $3 AND deleted_at IS NULL
            FOR UPDATE
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(kind);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return ServiceResult<bool>.Fail(new ServiceError(
                ErrorKind.NotFound, $"{kind} not found", $"The requested {kind} {id} was not found in mission {missionId}."));
        }

        var ownerId = reader.GetGuid(0);
        var currentRev = reader.GetInt64(1);

        if (ownerId != agentId)
        {
            return ServiceResult<bool>.Fail(new ServiceError(
                ErrorKind.Forbidden, "Ownership required", $"Only the creator of {kind} {id} may modify it."));
        }

        if (currentRev != expectedRevision)
        {
            return ServiceResult<bool>.Fail(new ServiceError(
                ErrorKind.PreconditionFailed,
                "Stale revision",
                $"If-Match revision {expectedRevision} does not match current revision {currentRev}."));
        }

        return ServiceResult<bool>.Ok(true);
    }

    private static async Task<Guid?> FindActiveNodeIdAsync(
        NpgsqlConnection conn, Guid missionId, string type, string semanticKey, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT id FROM knowledge.nodes
            WHERE mission_id = $1 AND type = $2 AND semantic_key = $3 AND deleted_at IS NULL
            LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(type);
        cmd.Parameters.AddWithValue(semanticKey);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is Guid g ? g : null;
    }

    private static async Task<bool> NodeExistsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid missionId, Guid nodeId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT 1 FROM knowledge.nodes WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(nodeId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> KnowledgeObjectExistsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid missionId, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT 1 FROM knowledge.knowledge_objects WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(id);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task InsertAssessmentEvidenceAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid assessmentId, Guid[] evidenceIds, CancellationToken ct)
    {
        foreach (var eid in evidenceIds)
        {
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO knowledge.assessment_evidence (assessment_id, evidence_id)
                VALUES ($1, $2)
                ON CONFLICT DO NOTHING
                """, conn, tx);
            cmd.Parameters.AddWithValue(assessmentId);
            cmd.Parameters.AddWithValue(eid);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    internal static NodeDto ReadNode(NpgsqlDataReader reader)
    {
        var id = reader.GetGuid(0);
        var missionId = reader.GetGuid(1);
        return new NodeDto(
            id,
            missionId,
            reader.GetGuid(2),
            reader.GetString(3),
            reader.GetString(4),
            PostgresHelpers.ParseJson(reader.GetString(5)),
            reader.GetFieldValue<string[]>(6),
            reader.GetInt64(7),
            reader.GetBoolean(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            PostgresHelpers.NodeLinks(missionId, id));
    }

    internal static RelationshipDto ReadRelationship(NpgsqlDataReader reader)
    {
        var id = reader.GetGuid(0);
        var missionId = reader.GetGuid(1);
        var sourceId = reader.GetGuid(3);
        var destId = reader.GetGuid(4);
        return new RelationshipDto(
            id,
            missionId,
            reader.GetGuid(2),
            sourceId,
            destId,
            reader.GetString(5),
            PostgresHelpers.ParseJson(reader.GetString(6)),
            reader.GetFieldValue<string[]>(7),
            reader.GetInt64(8),
            reader.GetBoolean(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetFieldValue<DateTimeOffset>(11),
            PostgresHelpers.RelationshipLinks(missionId, id, sourceId, destId));
    }

    private static EvidenceDto ReadEvidence(NpgsqlDataReader reader)
    {
        var id = reader.GetGuid(0);
        var missionId = reader.GetGuid(1);
        var targetId = reader.GetGuid(3);
        return new EvidenceDto(
            id,
            missionId,
            reader.GetGuid(2),
            targetId,
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.GetString(7),
            PostgresHelpers.ParseJson(reader.GetString(8)),
            reader.GetInt64(9),
            reader.GetBoolean(10),
            reader.GetFieldValue<DateTimeOffset>(11),
            reader.GetFieldValue<DateTimeOffset>(12),
            PostgresHelpers.EvidenceLinks(missionId, id, targetId));
    }
}
