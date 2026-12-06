using Npgsql;
using NpgsqlTypes;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Postgres;

public sealed class GraphRepository(NpgsqlDataSource dataSource, GraphBudgetOptions budget) : IGraphService
{
    private readonly NpgsqlDataSource _dataSource = dataSource;
    private readonly GraphBudgetOptions _budget = budget;

    public async Task<ServiceResult<GraphNeighborsResponse>> GetNeighborsAsync(
        Guid missionId, Guid centerNodeId, string direction, string? typeFilter, int limit, CancellationToken ct)
    {
        var normDir = NormalizeDirection(direction);
        if (normDir is null)
        {
            return ServiceResult<GraphNeighborsResponse>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid direction", "direction must be 'outgoing', 'incoming', or 'both'."));
        }

        string? normType = null;
        if (!string.IsNullOrWhiteSpace(typeFilter))
        {
            if (!Normalization.TryNormalizeType(typeFilter, out var t, out var err))
            {
                return ServiceResult<GraphNeighborsResponse>.Fail(new ServiceError(ErrorKind.Validation, "Invalid type filter", err!));
            }
            normType = t;
        }

        var maxEdges = Math.Clamp(limit, 1, _budget.MaxAllowedEdges);
        var maxNodes = Math.Min(_budget.MaxAllowedNodes, maxEdges + 1);

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await SetStatementTimeoutAsync(conn, tx, ct);

        if (!await PostgresHelpers.MissionExistsAsync(conn, tx, missionId, ct))
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<GraphNeighborsResponse>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found."));
        }

        if (!await NodeExistsAsync(conn, tx, missionId, centerNodeId, ct))
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<GraphNeighborsResponse>.Fail(new ServiceError(
                ErrorKind.NotFound, "Node not found", $"Center node {centerNodeId} was not found in mission {missionId}."));
        }

        await using var relCmd = new NpgsqlCommand("""
            SELECT r.id, r.mission_id, r.owner_id, r.source_id, r.destination_id, r.type, r.properties::text, r.tags, r.revision, r.is_quarantined, r.created_at, r.updated_at
            FROM knowledge.relationships r
            WHERE r.mission_id = $1
              AND r.deleted_at IS NULL
              AND ($3::text IS NULL OR r.type = $3)
              AND (
                    ($4 IN ('outgoing', 'both') AND r.source_id = $2)
                 OR ($4 IN ('incoming', 'both') AND r.destination_id = $2)
              )
            ORDER BY r.created_at DESC, r.id DESC
            LIMIT $5
            """, conn, tx);
        relCmd.Parameters.AddWithValue(missionId);
        relCmd.Parameters.AddWithValue(centerNodeId);
        relCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normType ?? DBNull.Value });
        relCmd.Parameters.AddWithValue(normDir);
        relCmd.Parameters.AddWithValue(maxEdges + 1);

        var rels = new List<RelationshipDto>(maxEdges + 1);
        await using (var reader = await relCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rels.Add(KnowledgeRepository.ReadRelationship(reader));
            }
        }

        var truncated = rels.Count > maxEdges;
        if (truncated) rels.RemoveAt(rels.Count - 1);

        var nodeIds = new HashSet<Guid> { centerNodeId };
        foreach (var r in rels)
        {
            nodeIds.Add(r.SourceId);
            nodeIds.Add(r.DestinationId);
        }

        var nodes = await LoadNodesByIdsAsync(conn, tx, missionId, [.. nodeIds.Take(maxNodes)], ct);
        await tx.CommitAsync(ct);

        var truncInfo = new GraphTruncationInfo(
            truncated,
            truncated ? "edge_limit_reached" : null,
            1,
            nodes.Count,
            rels.Count,
            null);

        return ServiceResult<GraphNeighborsResponse>.Ok(new GraphNeighborsResponse(
            missionId,
            centerNodeId,
            nodes,
            rels,
            truncInfo,
            [
                new($"/api/v1/missions/{missionId}/graph/neighbors?nodeId={centerNodeId}", "self"),
                new($"/api/v1/missions/{missionId}/nodes/{centerNodeId}", "center")
            ]));
    }

    public async Task<ServiceResult<GraphTraverseResponse>> TraverseAsync(Guid missionId, GraphTraverseRequest request, CancellationToken ct)
    {
        if (request.StartNodeId == Guid.Empty)
        {
            return ServiceResult<GraphTraverseResponse>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "startNodeId is required."));
        }

        var normDir = NormalizeDirection(request.Direction);
        if (normDir is null)
        {
            return ServiceResult<GraphTraverseResponse>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid direction", "direction must be 'outgoing', 'incoming', or 'both'."));
        }

        var maxDepth = Math.Clamp(request.MaxDepth <= 0 ? _budget.DefaultDepth : request.MaxDepth, 1, _budget.MaxDepth);
        var maxNodes = Math.Clamp(request.MaxNodes <= 0 ? _budget.DefaultMaxNodes : request.MaxNodes, 1, _budget.MaxAllowedNodes);
        var maxEdges = Math.Clamp(request.MaxEdges <= 0 ? _budget.DefaultMaxEdges : request.MaxEdges, 1, _budget.MaxAllowedEdges);
        var maxFanOut = Math.Clamp(request.MaxFanOut <= 0 ? _budget.DefaultMaxFanOut : request.MaxFanOut, 1, _budget.MaxAllowedFanOut);

        string[]? relTypes = null;
        if (request.RelationshipTypes is { Count: > 0 })
        {
            var list = new List<string>(request.RelationshipTypes.Count);
            foreach (var rt in request.RelationshipTypes)
            {
                if (!Normalization.TryNormalizeType(rt, out var t, out var err))
                    return ServiceResult<GraphTraverseResponse>.Fail(new ServiceError(ErrorKind.Validation, "Invalid relationship type", err!));
                list.Add(t);
            }
            relTypes = [.. list];
        }

        string[]? nodeTypes = null;
        if (request.NodeTypes is { Count: > 0 })
        {
            var list = new List<string>(request.NodeTypes.Count);
            foreach (var nt in request.NodeTypes)
            {
                if (!Normalization.TryNormalizeType(nt, out var t, out var err))
                    return ServiceResult<GraphTraverseResponse>.Fail(new ServiceError(ErrorKind.Validation, "Invalid node type", err!));
                list.Add(t);
            }
            nodeTypes = [.. list];
        }

        string[]? tags = null;
        if (request.Tags is { Count: > 0 })
        {
            if (!Normalization.TryNormalizeTags(request.Tags, out var normTags, out var err))
                return ServiceResult<GraphTraverseResponse>.Fail(new ServiceError(ErrorKind.Validation, "Invalid tags", err!));
            tags = normTags;
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await SetStatementTimeoutAsync(conn, tx, ct);

        if (!await PostgresHelpers.MissionExistsAsync(conn, tx, missionId, ct))
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<GraphTraverseResponse>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found."));
        }

        if (!await NodeExistsAsync(conn, tx, missionId, request.StartNodeId, ct))
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<GraphTraverseResponse>.Fail(new ServiceError(
                ErrorKind.NotFound, "Start node not found", $"Node {request.StartNodeId} was not found in mission {missionId}."));
        }

        await using var cmd = new NpgsqlCommand("""
            WITH RECURSIVE walk AS (
                SELECT
                    $2::uuid AS node_id,
                    NULL::uuid AS rel_id,
                    0 AS depth,
                    ARRAY[$2::uuid] AS path
                UNION ALL
                SELECT
                    step.next_node_id,
                    step.rel_id,
                    w.depth + 1,
                    w.path || step.next_node_id
                FROM walk w
                CROSS JOIN LATERAL (
                    SELECT
                        CASE WHEN r.source_id = w.node_id THEN r.destination_id ELSE r.source_id END AS next_node_id,
                        r.id AS rel_id
                    FROM knowledge.relationships r
                    JOIN knowledge.nodes n
                      ON n.mission_id = r.mission_id
                     AND n.id = (CASE WHEN r.source_id = w.node_id THEN r.destination_id ELSE r.source_id END)
                    WHERE r.mission_id = $1
                      AND r.deleted_at IS NULL
                      AND n.deleted_at IS NULL
                      AND (
                            ($3 IN ('outgoing', 'both') AND r.source_id = w.node_id)
                         OR ($3 IN ('incoming', 'both') AND r.destination_id = w.node_id)
                      )
                      AND ($4::text[] IS NULL OR r.type = ANY($4))
                      AND ($5::text[] IS NULL OR n.type = ANY($5))
                      AND ($6::text[] IS NULL OR n.tags && $6)
                      AND NOT ((CASE WHEN r.source_id = w.node_id THEN r.destination_id ELSE r.source_id END) = ANY(w.path))
                    ORDER BY r.created_at DESC, r.id DESC
                    LIMIT $8
                ) step
                WHERE w.depth < $7
            ),
            bounded_walk AS (
                SELECT node_id, rel_id, depth
                FROM walk
                LIMIT $9
            )
            SELECT node_id, rel_id, depth FROM bounded_walk
            """, conn, tx);

        var workLimit = Math.Max(maxNodes, maxEdges) + 1;
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(request.StartNodeId);
        cmd.Parameters.AddWithValue(normDir);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)relTypes ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)nodeTypes ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)tags ?? DBNull.Value });
        cmd.Parameters.AddWithValue(maxDepth);
        cmd.Parameters.AddWithValue(maxFanOut);
        cmd.Parameters.AddWithValue(workLimit);

        var nodeSet = new HashSet<Guid>();
        var relSet = new HashSet<Guid>();
        var maxDepthReached = 0;
        var rowCount = 0;

        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rowCount++;
                var nid = reader.GetGuid(0);
                if (nodeSet.Count < maxNodes) nodeSet.Add(nid);
                if (!reader.IsDBNull(1) && relSet.Count < maxEdges) relSet.Add(reader.GetGuid(1));
                var d = reader.GetInt32(2);
                if (d > maxDepthReached) maxDepthReached = d;
            }
        }

        var truncated = rowCount >= workLimit || nodeSet.Count >= maxNodes || relSet.Count >= maxEdges;
        string? truncReason = rowCount >= workLimit ? "work_budget_reached"
            : nodeSet.Count >= maxNodes ? "max_nodes_reached"
            : relSet.Count >= maxEdges ? "max_edges_reached"
            : null;

        var nodes = await LoadNodesByIdsAsync(conn, tx, missionId, [.. nodeSet], ct);
        var rels = await LoadRelationshipsByIdsAsync(conn, tx, missionId, [.. relSet], ct);
        await tx.CommitAsync(ct);

        return ServiceResult<GraphTraverseResponse>.Ok(new GraphTraverseResponse(
            missionId,
            request.StartNodeId,
            nodes,
            rels,
            new GraphTruncationInfo(truncated, truncReason, maxDepthReached, nodes.Count, rels.Count, null),
            [
                new($"/api/v1/missions/{missionId}/graph/traverse", "self", "POST"),
                new($"/api/v1/missions/{missionId}/nodes/{request.StartNodeId}", "start")
            ]));
    }

    public async Task<ServiceResult<GraphConnectionsResponse>> FindConnectionsAsync(Guid missionId, GraphConnectionsRequest request, CancellationToken ct)
    {
        if (request.SourceNodeId == Guid.Empty || request.TargetNodeId == Guid.Empty)
        {
            return ServiceResult<GraphConnectionsResponse>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "sourceNodeId and targetNodeId are required."));
        }

        var normDir = NormalizeDirection(request.Direction);
        if (normDir is null)
        {
            return ServiceResult<GraphConnectionsResponse>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid direction", "direction must be 'outgoing', 'incoming', or 'both'."));
        }

        var maxDepth = Math.Clamp(request.MaxDepth <= 0 ? 4 : request.MaxDepth, 1, _budget.MaxDepth);
        var maxPaths = Math.Clamp(request.MaxPaths <= 0 ? 5 : request.MaxPaths, 1, 20);
        var maxVisited = Math.Clamp(request.MaxVisitedNodes <= 0 ? _budget.DefaultMaxNodes : request.MaxVisitedNodes, 1, _budget.MaxAllowedNodes);
        var maxFanOut = Math.Clamp(request.MaxFanOut <= 0 ? _budget.DefaultMaxFanOut : request.MaxFanOut, 1, _budget.MaxAllowedFanOut);

        string[]? relTypes = null;
        if (request.RelationshipTypes is { Count: > 0 })
        {
            var list = new List<string>(request.RelationshipTypes.Count);
            foreach (var rt in request.RelationshipTypes)
            {
                if (!Normalization.TryNormalizeType(rt, out var t, out var err))
                    return ServiceResult<GraphConnectionsResponse>.Fail(new ServiceError(ErrorKind.Validation, "Invalid relationship type", err!));
                list.Add(t);
            }
            relTypes = [.. list];
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await SetStatementTimeoutAsync(conn, tx, ct);

        if (!await PostgresHelpers.MissionExistsAsync(conn, tx, missionId, ct))
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<GraphConnectionsResponse>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found."));
        }

        if (!await NodeExistsAsync(conn, tx, missionId, request.SourceNodeId, ct) ||
            !await NodeExistsAsync(conn, tx, missionId, request.TargetNodeId, ct))
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<GraphConnectionsResponse>.Fail(new ServiceError(
                ErrorKind.NotFound, "Node not found", $"Both sourceNodeId and targetNodeId must reference active nodes in mission {missionId}."));
        }

        if (request.SourceNodeId == request.TargetNodeId)
        {
            var selfNodes = await LoadNodesByIdsAsync(conn, tx, missionId, [request.SourceNodeId], ct);
            await tx.CommitAsync(ct);
            return ServiceResult<GraphConnectionsResponse>.Ok(new GraphConnectionsResponse(
                missionId,
                request.SourceNodeId,
                request.TargetNodeId,
                [new GraphPathDto([request.SourceNodeId], [])],
                selfNodes,
                [],
                new GraphTruncationInfo(false, null, 0, 1, 0, null),
                [new($"/api/v1/missions/{missionId}/graph/connections", "self", "POST")]));
        }

        await using var cmd = new NpgsqlCommand("""
            WITH RECURSIVE paths AS (
                SELECT
                    $2::uuid AS curr_id,
                    ARRAY[$2::uuid] AS node_path,
                    ARRAY[]::uuid[] AS rel_path,
                    0 AS depth
                UNION ALL
                SELECT
                    step.next_id,
                    p.node_path || step.next_id,
                    p.rel_path || step.rel_id,
                    p.depth + 1
                FROM paths p
                CROSS JOIN LATERAL (
                    SELECT
                        CASE WHEN r.source_id = p.curr_id THEN r.destination_id ELSE r.source_id END AS next_id,
                        r.id AS rel_id
                    FROM knowledge.relationships r
                    WHERE r.mission_id = $1
                      AND r.deleted_at IS NULL
                      AND (
                            ($4 IN ('outgoing', 'both') AND r.source_id = p.curr_id)
                         OR ($4 IN ('incoming', 'both') AND r.destination_id = p.curr_id)
                      )
                      AND ($5::text[] IS NULL OR r.type = ANY($5))
                      AND NOT ((CASE WHEN r.source_id = p.curr_id THEN r.destination_id ELSE r.source_id END) = ANY(p.node_path))
                    ORDER BY r.created_at DESC, r.id DESC
                    LIMIT $7
                ) step
                WHERE p.depth < $6
                  AND p.curr_id <> $3
            ),
            bounded AS (
                SELECT curr_id, node_path, rel_path, depth
                FROM paths
                LIMIT $8
            )
            SELECT node_path, rel_path, depth
            FROM bounded
            WHERE curr_id = $3
            ORDER BY depth ASC
            LIMIT $9
            """, conn, tx);

        var workLimit = maxVisited * 4;
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(request.SourceNodeId);
        cmd.Parameters.AddWithValue(request.TargetNodeId);
        cmd.Parameters.AddWithValue(normDir);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)relTypes ?? DBNull.Value });
        cmd.Parameters.AddWithValue(maxDepth);
        cmd.Parameters.AddWithValue(maxFanOut);
        cmd.Parameters.AddWithValue(workLimit);
        cmd.Parameters.AddWithValue(maxPaths + 1);

        var matchedPaths = new List<GraphPathDto>(maxPaths + 1);
        var nodeSet = new HashSet<Guid>();
        var relSet = new HashSet<Guid>();
        var maxDepthReached = 0;

        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var nPath = reader.GetFieldValue<Guid[]>(0);
                var rPath = reader.GetFieldValue<Guid[]>(1);
                var d = reader.GetInt32(2);
                if (d > maxDepthReached) maxDepthReached = d;
                matchedPaths.Add(new GraphPathDto(nPath, rPath));
                foreach (var n in nPath) nodeSet.Add(n);
                foreach (var r in rPath) relSet.Add(r);
            }
        }

        var truncated = matchedPaths.Count > maxPaths;
        if (truncated) matchedPaths.RemoveAt(matchedPaths.Count - 1);

        var nodes = await LoadNodesByIdsAsync(conn, tx, missionId, [.. nodeSet], ct);
        var rels = await LoadRelationshipsByIdsAsync(conn, tx, missionId, [.. relSet], ct);
        await tx.CommitAsync(ct);

        return ServiceResult<GraphConnectionsResponse>.Ok(new GraphConnectionsResponse(
            missionId,
            request.SourceNodeId,
            request.TargetNodeId,
            matchedPaths,
            nodes,
            rels,
            new GraphTruncationInfo(
                truncated,
                truncated ? "max_paths_reached" : null,
                maxDepthReached,
                nodes.Count,
                rels.Count,
                null),
            [new($"/api/v1/missions/{missionId}/graph/connections", "self", "POST")]));
    }

    private async Task SetStatementTimeoutAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        var timeoutMs = Math.Clamp(_budget.StatementTimeoutMs, 250, 30000);
        await using var cmd = new NpgsqlCommand($"SET LOCAL statement_timeout = '{timeoutMs}ms'", conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string? NormalizeDirection(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "both";
        return dir.Trim().ToLowerInvariant() switch
        {
            "outgoing" => "outgoing",
            "incoming" => "incoming",
            "both" => "both",
            _ => null
        };
    }

    private static async Task<bool> NodeExistsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid missionId, Guid nodeId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM knowledge.nodes WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL", conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(nodeId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<List<NodeDto>> LoadNodesByIdsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid missionId, Guid[] ids, CancellationToken ct)
    {
        var result = new List<NodeDto>(ids.Length);
        if (ids.Length == 0) return result;
        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, owner_id, type, semantic_key, properties::text, tags, revision, is_quarantined, created_at, updated_at
            FROM knowledge.nodes
            WHERE mission_id = $1 AND id = ANY($2) AND deleted_at IS NULL
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(KnowledgeRepository.ReadNode(reader));
        }
        return result;
    }

    private static async Task<List<RelationshipDto>> LoadRelationshipsByIdsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid missionId, Guid[] ids, CancellationToken ct)
    {
        var result = new List<RelationshipDto>(ids.Length);
        if (ids.Length == 0) return result;
        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, owner_id, source_id, destination_id, type, properties::text, tags, revision, is_quarantined, created_at, updated_at
            FROM knowledge.relationships
            WHERE mission_id = $1 AND id = ANY($2) AND deleted_at IS NULL
            """, conn, tx);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(KnowledgeRepository.ReadRelationship(reader));
        }
        return result;
    }
}
