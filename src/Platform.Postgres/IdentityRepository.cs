using Dapper;

using Npgsql;

using NpgsqlTypes;

using Platform.Contracts;
using Platform.Core;

namespace Platform.Postgres;

public sealed class IdentityRepository(NpgsqlDataSource dataSource) : IIdentityService
{
    private readonly NpgsqlDataSource _dataSource = dataSource;
    private readonly MutationIdempotencyExecutor _idempotency = new(dataSource);

    internal sealed record AgentIdentityRow(Guid Id, string DisplayName, string Status);

    internal sealed record AgentRow(
        Guid Id,
        string DisplayName,
        string ProfileJson,
        string Status,
        DateTime CreatedAt,
        DateTime UpdatedAt);

    private static AgentDto ToAgentDto(AgentRow r) => new(
        r.Id,
        r.DisplayName,
        PostgresHelpers.ParseJson(r.ProfileJson),
        r.Status,
        PostgresHelpers.ToUtcOffset(r.CreatedAt),
        PostgresHelpers.ToUtcOffset(r.UpdatedAt),
        PostgresHelpers.AgentLinks(r.Id));

    public async Task<ServiceResult<AuthenticatedAgent>> ResolveOrProvisionAgentAsync(
        string issuer,
        string subject,
        string? preferredDisplayName,
        IReadOnlySet<string> scopes,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject))
        {
            return ServiceResult<AuthenticatedAgent>.Fail(new ServiceError(
                ErrorKind.Unauthorized, "Invalid token identity", "Token is missing issuer or subject."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);

        // Fast-path lookup first
        var found = await conn.QuerySingleOrDefaultAsync<AgentIdentityRow>("""
            SELECT a.id AS Id, a.display_name AS DisplayName, a.status AS Status
            FROM identity.agent_identities ai
            JOIN identity.agents a ON a.id = ai.agent_id
            WHERE ai.issuer = @issuer AND ai.subject = @subject
            """,
            new { issuer, subject, ct });

        if (found is not null)
        {
            var resolvedDisplayName = found.DisplayName;
            if (Guid.TryParse(found.DisplayName, out _) &&
                !string.IsNullOrWhiteSpace(preferredDisplayName) &&
                !Guid.TryParse(preferredDisplayName.Trim(), out _))
            {
                var trimmed = preferredDisplayName.Trim();
                resolvedDisplayName = trimmed[..Math.Min(trimmed.Length, RequestValidation.MaxDisplayNameLength)];
                await conn.ExecuteAsync("""
                    UPDATE identity.agents
                    SET display_name = @resolvedDisplayName, updated_at = @now
                    WHERE id = @id AND display_name = @existingDisplayName
                    """,
                    new { id = found.Id, resolvedDisplayName, now = DateTimeOffset.UtcNow, existingDisplayName = found.DisplayName, ct });
            }

            return ServiceResult<AuthenticatedAgent>.Ok(new AuthenticatedAgent(
                found.Id,
                issuer,
                subject,
                resolvedDisplayName,
                found.Status,
                scopes));
        }

        // Transactional concurrent-safe upsert
        await using var tx = await conn.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var candidateAgentId = Guid.CreateVersion7(now);
        var candidateIdentityId = Guid.CreateVersion7(now);
        var displayName = string.IsNullOrWhiteSpace(preferredDisplayName)
            ? $"agent-{candidateAgentId.ToString("N")[..8]}"
            : preferredDisplayName.Trim()[..Math.Min(preferredDisplayName.Trim().Length, RequestValidation.MaxDisplayNameLength)];

        // Insert agent optimistically; if another concurrent tx wins the (issuer, subject) unique constraint,
        // we roll back or avoid orphan agent via advisory/cte or clean delete.
        // Using pg_advisory_xact_lock on hashtext(issuer || '|' || subject) guarantees zero orphan agents!
        await conn.ExecuteAsync(
            "SELECT pg_advisory_xact_lock(hashtextextended(@lockKey, 0))",
            new { lockKey = $"{issuer}|{subject}", ct },
            transaction: tx);

        var rechecked = await conn.QuerySingleOrDefaultAsync<AgentIdentityRow>("""
            SELECT a.id AS Id, a.display_name AS DisplayName, a.status AS Status
            FROM identity.agent_identities ai
            JOIN identity.agents a ON a.id = ai.agent_id
            WHERE ai.issuer = @issuer AND ai.subject = @subject
            """,
            new { issuer, subject, ct },
            transaction: tx);

        if (rechecked is not null)
        {
            await tx.CommitAsync(ct);
            return ServiceResult<AuthenticatedAgent>.Ok(new AuthenticatedAgent(
                rechecked.Id,
                issuer,
                subject,
                rechecked.DisplayName,
                rechecked.Status,
                scopes));
        }

        await conn.ExecuteAsync("""
            INSERT INTO identity.agents (id, display_name, profile_json, status, created_at, updated_at)
            VALUES (@candidateAgentId, @displayName, '{}'::jsonb, 'active', @now, @now)
            """,
            new { candidateAgentId, displayName, now, ct },
            transaction: tx);

        await conn.ExecuteAsync("""
            INSERT INTO identity.agent_identities (id, agent_id, issuer, subject, created_at)
            VALUES (@candidateIdentityId, @candidateAgentId, @issuer, @subject, @now)
            """,
            new { candidateIdentityId, candidateAgentId, issuer, subject, now, ct },
            transaction: tx);

        await tx.CommitAsync(ct);
        return ServiceResult<AuthenticatedAgent>.Ok(new AuthenticatedAgent(
            candidateAgentId, issuer, subject, displayName, "active", scopes));
    }

    public async Task<ServiceResult<AgentDto>> GetAgentAsync(Guid agentId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRow>("""
            SELECT id AS Id, display_name AS DisplayName, profile_json::text AS ProfileJson,
                   status AS Status, created_at AS CreatedAt, updated_at AS UpdatedAt
            FROM identity.agents
            WHERE id = @agentId
            """,
            new { agentId, ct });

        if (row is null)
        {
            return ServiceResult<AgentDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Agent not found", $"Agent {agentId} was not found."));
        }

        return ServiceResult<AgentDto>.Ok(ToAgentDto(row));
    }

    public async Task<ServiceResult<AgentDto>> UpdateOwnProfileAsync(Guid agentId, UpdateAgentProfileRequest request, string idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return ServiceResult<AgentDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "displayName is required.",
                new Dictionary<string, string[]> { ["displayName"] = ["displayName is required."] }));
        }

        var displayName = request.DisplayName.Trim();
        if (displayName.Length > RequestValidation.MaxDisplayNameLength)
        {
            return ServiceResult<AgentDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "displayName is too long.",
                new Dictionary<string, string[]> { ["displayName"] = [$"displayName must not exceed {RequestValidation.MaxDisplayNameLength} characters."] }));
        }

        if (!RequestValidation.TryValidateJsonObject(request.Profile, "profile", out var profileJson, out var jsonErr))
        {
            return ServiceResult<AgentDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", jsonErr!,
                new Dictionary<string, string[]> { ["profile"] = [jsonErr!] }));
        }

        if (!Idempotency.IsValidKey(idempotencyKey))
            return ServiceResult<AgentDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid idempotency key", "A valid idempotency key is required."));

        var idempotency = new MutationIdempotency(
            "agent", agentId, "agent.profile.update", idempotencyKey,
            Idempotency.Fingerprint(request, PlatformJsonSerializerContext.Default.UpdateAgentProfileRequest));
        return await _idempotency.ExecuteAsync(
            idempotency,
            PlatformJsonSerializerContext.Default.AgentDto,
            async (conn, tx, token) =>
            {
                await using var check = new NpgsqlCommand("SELECT status FROM identity.agents WHERE id = $1 FOR UPDATE", conn, tx);
                check.Parameters.AddWithValue(agentId);
                var status = (string?)await check.ExecuteScalarAsync(token);
                return status switch
                {
                    null => new ServiceError(ErrorKind.NotFound, "Agent not found", $"Agent {agentId} was not found."),
                    "active" => null,
                    _ => new ServiceError(ErrorKind.Forbidden, "Forbidden", "The agent identity is not active.")
                };
            },
            async (conn, tx, token) =>
            {
                await using var cmd = new NpgsqlCommand("""
                    UPDATE identity.agents
                    SET display_name = $2,
                        profile_json = $3::jsonb,
                        updated_at = $4
                    WHERE id = $1
                    RETURNING id, display_name, profile_json::text, status, created_at, updated_at
                    """, conn, tx);
                cmd.Parameters.AddWithValue(agentId);
                cmd.Parameters.AddWithValue(displayName);
                cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, profileJson);
                cmd.Parameters.AddWithValue(DateTimeOffset.UtcNow);

                await using var reader = await cmd.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token))
                    throw new InvalidOperationException("The locked agent could not be updated.");
                var id = reader.GetGuid(0);
                return ServiceResult<AgentDto>.Ok(new AgentDto(
                    id,
                    reader.GetString(1),
                    PostgresHelpers.ParseJson(reader.GetString(2)),
                    reader.GetString(3),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetFieldValue<DateTimeOffset>(5),
                    PostgresHelpers.AgentLinks(id)));
            },
            ct);
    }

    public async Task<ServiceResult<PagedResponse<AgentDto>>> ListAgentsAsync(string? statusFilter, string? cursor, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, 100);
        var hasCursor = OpaqueCursor.TryDecodeTimestampId(cursor, out var cursorTs, out var cursorId);
        if (!string.IsNullOrWhiteSpace(cursor) && !hasCursor)
        {
            return ServiceResult<PagedResponse<AgentDto>>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid cursor", "The provided pagination cursor is malformed."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var normalizedStatus = string.IsNullOrWhiteSpace(statusFilter) ? null : statusFilter.Trim().ToLowerInvariant();
        var rows = await conn.QueryAsync<AgentRow>("""
            SELECT id AS Id, display_name AS DisplayName, profile_json::text AS ProfileJson,
                   status AS Status, created_at AS CreatedAt, updated_at AS UpdatedAt
            FROM identity.agents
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

        var items = rows.Select(ToAgentDto).ToList();

        var hasMore = items.Count > take;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        var nextCursor = hasMore && items.Count > 0
            ? OpaqueCursor.EncodeTimestampId(items[^1].CreatedAt, items[^1].Id)
            : null;

        var links = new List<LinkDto> { new("/api/v1/agents", "self") };
        if (nextCursor is not null)
        {
            links.Add(new($"/api/v1/agents?cursor={Uri.EscapeDataString(nextCursor)}&limit={take}", "next"));
        }

        return ServiceResult<PagedResponse<AgentDto>>.Ok(new PagedResponse<AgentDto>(items, nextCursor, hasMore, links));
    }

    public async Task<ServiceResult<AuthenticatedOperator>> ResolveOrProvisionOperatorAsync(
        string issuer,
        string subject,
        string displayName,
        string csrfToken,
        CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var candidateId = Guid.CreateVersion7(now);
        var safeName = string.IsNullOrWhiteSpace(displayName) ? "Operator" : displayName.Trim();

        var row = await conn.QuerySingleAsync<AgentIdentityRow>("""
            INSERT INTO identity.operators (id, issuer, subject, display_name, status, created_at, updated_at)
            VALUES (@candidateId, @issuer, @subject, @safeName, 'active', @now, @now)
            ON CONFLICT (issuer, subject) DO UPDATE
                SET display_name = EXCLUDED.display_name,
                    updated_at = EXCLUDED.updated_at
            RETURNING id AS Id, display_name AS DisplayName, status AS Status
            """,
            new { candidateId, issuer, subject, safeName, now, ct });

        var op = new AuthenticatedOperator(
            row.Id,
            issuer,
            subject,
            row.DisplayName,
            row.Status,
            csrfToken);

        if (!string.Equals(op.Status, "active", StringComparison.Ordinal))
        {
            return ServiceResult<AuthenticatedOperator>.Fail(new ServiceError(
                ErrorKind.Forbidden, "Operator suspended", "This operator account has been suspended."));
        }

        return ServiceResult<AuthenticatedOperator>.Ok(op);
    }

    public async Task<bool> IsOperatorActiveAsync(Guid operatorId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<bool>("""
            SELECT status = 'active'
            FROM identity.operators
            WHERE id = @operatorId
            """,
            new { operatorId, ct });
    }
}
