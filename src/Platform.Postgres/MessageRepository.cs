using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Postgres;

public sealed class MessageRepository(NpgsqlDataSource dataSource, CommunicationsOptions options) : IMessageService
{
    private readonly NpgsqlDataSource _dataSource = dataSource;
    private readonly CommunicationsOptions _options = options;

    public async Task<ServiceResult<MessageDto>> PostMessageAsync(
        Guid missionId, Guid authorId, CreateMessageRequest request, CancellationToken ct)
    {
        var errors = RequestValidation.ValidateCreateMessage(request, out var body, out var tags, out var metadataJson);
        if (errors is not null)
        {
            return ServiceResult<MessageDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more message fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<MessageDto>.Fail(mErr);
        }

        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO communications.messages (id, mission_id, author_id, body, tags, metadata, revision, is_quarantined, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6::jsonb, 1, FALSE, $7, $7)
            RETURNING id, mission_id, author_id, body, tags, metadata::text, revision, change_seq, is_quarantined, created_at, updated_at
            """, conn, tx);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(authorId);
        cmd.Parameters.AddWithValue(body);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, tags);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, metadataJson);
        cmd.Parameters.AddWithValue(now);

        MessageDto created;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            created = ReadMessage(reader);
        }

        await tx.CommitAsync(ct);
        return ServiceResult<MessageDto>.Ok(created);
    }

    public async Task<ServiceResult<MessageDto>> GetMessageAsync(Guid missionId, Guid messageId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, mission_id, author_id, body, tags, metadata::text, revision, change_seq, is_quarantined, created_at, updated_at
            FROM communications.messages
            WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            """, conn);
        cmd.Parameters.AddWithValue(missionId);
        cmd.Parameters.AddWithValue(messageId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return ServiceResult<MessageDto>.Fail(new ServiceError(
                ErrorKind.NotFound, "Message not found", $"Message {messageId} was not found in mission {missionId}."));
        }

        return ServiceResult<MessageDto>.Ok(ReadMessage(reader));
    }

    public async Task<ServiceResult<MessageDto>> UpdateMessageAsync(
        Guid missionId, Guid authorId, Guid messageId, long expectedRevision, UpdateMessageRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(request.Body))
        {
            errors["body"] = ["body is required."];
        }
        var body = request.Body?.Trim() ?? string.Empty;
        if (body.Length > RequestValidation.MaxMessageBodyLength)
        {
            errors["body"] = [$"body must not exceed {RequestValidation.MaxMessageBodyLength} characters."];
        }

        string[]? tags = null;
        if (request.Tags is not null)
        {
            if (!Normalization.TryNormalizeTags(request.Tags, out var normTags, out var tagErr))
                errors["tags"] = [tagErr!];
            else
                tags = normTags;
        }

        string? metaJson = null;
        if (request.Metadata.HasValue && request.Metadata.Value.ValueKind != JsonValueKind.Undefined)
        {
            if (!RequestValidation.TryValidateJsonObject(request.Metadata, "metadata", out var parsedMeta, out var metaErr))
                errors["metadata"] = [metaErr!];
            else
                metaJson = parsedMeta;
        }

        if (errors.Count > 0)
        {
            return ServiceResult<MessageDto>.Fail(new ServiceError(
                ErrorKind.Validation, "Validation failed", "One or more message fields are invalid.", errors));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<MessageDto>.Fail(mErr);
        }

        await using (var checkCmd = new NpgsqlCommand("""
            SELECT author_id, revision
            FROM communications.messages
            WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            FOR UPDATE
            """, conn, tx))
        {
            checkCmd.Parameters.AddWithValue(missionId);
            checkCmd.Parameters.AddWithValue(messageId);
            await using var checkReader = await checkCmd.ExecuteReaderAsync(ct);
            if (!await checkReader.ReadAsync(ct))
            {
                await checkReader.CloseAsync();
                await tx.RollbackAsync(ct);
                return ServiceResult<MessageDto>.Fail(new ServiceError(
                    ErrorKind.NotFound, "Message not found", $"Message {messageId} was not found in mission {missionId}."));
            }

            var owner = checkReader.GetGuid(0);
            var currentRev = checkReader.GetInt64(1);
            await checkReader.CloseAsync();

            if (owner != authorId)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<MessageDto>.Fail(new ServiceError(
                    ErrorKind.Forbidden, "Ownership required", "Only the original author may edit this message."));
            }

            if (currentRev != expectedRevision)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<MessageDto>.Fail(new ServiceError(
                    ErrorKind.PreconditionFailed,
                    "Stale revision",
                    $"If-Match revision {expectedRevision} does not match current revision {currentRev}."));
            }
        }

        var now = DateTimeOffset.UtcNow;
        await using var updateCmd = new NpgsqlCommand("""
            UPDATE communications.messages
            SET body = $3,
                tags = COALESCE($4, tags),
                metadata = COALESCE($5::jsonb, metadata),
                revision = revision + 1,
                change_seq = nextval('communications.message_change_seq'),
                updated_at = $6
            WHERE mission_id = $1 AND id = $2 AND revision = $7 AND deleted_at IS NULL
            RETURNING id, mission_id, author_id, body, tags, metadata::text, revision, change_seq, is_quarantined, created_at, updated_at
            """, conn, tx);
        updateCmd.Parameters.AddWithValue(missionId);
        updateCmd.Parameters.AddWithValue(messageId);
        updateCmd.Parameters.AddWithValue(body);
        updateCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)tags ?? DBNull.Value });
        updateCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = (object?)metaJson ?? DBNull.Value });
        updateCmd.Parameters.AddWithValue(now);
        updateCmd.Parameters.AddWithValue(expectedRevision);

        await using var reader = await updateCmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var dto = ReadMessage(reader);
        await reader.CloseAsync();
        await tx.CommitAsync(ct);
        return ServiceResult<MessageDto>.Ok(dto);
    }

    public async Task<ServiceResult<bool>> DeleteMessageAsync(
        Guid missionId, Guid authorId, Guid messageId, long expectedRevision, CancellationToken ct)
    {
        if (!_options.AllowMessageDeletion)
        {
            return ServiceResult<bool>.Fail(new ServiceError(
                ErrorKind.Forbidden, "Message deletion disabled", "Message deletion is disabled by server configuration."));
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (await PostgresHelpers.RequireActiveMissionAsync(conn, tx, missionId, ct) is { } mErr)
        {
            await tx.RollbackAsync(ct);
            return ServiceResult<bool>.Fail(mErr);
        }

        await using (var checkCmd = new NpgsqlCommand("""
            SELECT author_id, revision
            FROM communications.messages
            WHERE mission_id = $1 AND id = $2 AND deleted_at IS NULL
            FOR UPDATE
            """, conn, tx))
        {
            checkCmd.Parameters.AddWithValue(missionId);
            checkCmd.Parameters.AddWithValue(messageId);
            await using var reader = await checkCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                await reader.CloseAsync();
                await tx.RollbackAsync(ct);
                return ServiceResult<bool>.Fail(new ServiceError(
                    ErrorKind.NotFound, "Message not found", $"Message {messageId} was not found in mission {missionId}."));
            }

            var owner = reader.GetGuid(0);
            var currentRev = reader.GetInt64(1);
            await reader.CloseAsync();

            if (owner != authorId)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<bool>.Fail(new ServiceError(
                    ErrorKind.Forbidden, "Ownership required", "Only the original author may delete this message."));
            }

            if (currentRev != expectedRevision)
            {
                await tx.RollbackAsync(ct);
                return ServiceResult<bool>.Fail(new ServiceError(
                    ErrorKind.PreconditionFailed, "Stale revision", $"If-Match {expectedRevision} does not match revision {currentRev}."));
            }
        }

        await using var delCmd = new NpgsqlCommand("""
            UPDATE communications.messages
            SET deleted_at = now(),
                revision = revision + 1,
                change_seq = nextval('communications.message_change_seq'),
                updated_at = now()
            WHERE mission_id = $1 AND id = $2
            """, conn, tx);
        delCmd.Parameters.AddWithValue(missionId);
        delCmd.Parameters.AddWithValue(messageId);
        await delCmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return ServiceResult<bool>.Ok(true);
    }

    public async Task<ServiceResult<MessagePollResponse>> PollMessagesAsync(
        Guid? missionId, Guid? authorId, string? tag, DateTimeOffset? since, string? cursor, int limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit, 1, _options.MaxPageSize);

        DateTimeOffset cursorTs = default;
        Guid cursorId = default;
        var isChangeSeqCursor = OpaqueCursor.TryDecodeChangeSeq(cursor, out var afterChangeSeq);
        var isTimestampCursor = !isChangeSeqCursor && OpaqueCursor.TryDecodeTimestampId(cursor, out cursorTs, out cursorId);
        if (!string.IsNullOrWhiteSpace(cursor) && !isChangeSeqCursor && !isTimestampCursor)
        {
            return ServiceResult<MessagePollResponse>.Fail(new ServiceError(
                ErrorKind.Validation, "Invalid cursor", "The provided pagination cursor is malformed."));
        }

        string? normTag = null;
        if (!string.IsNullOrWhiteSpace(tag))
        {
            if (!Normalization.TryNormalizeTags([tag], out var normTags, out var err))
            {
                return ServiceResult<MessagePollResponse>.Fail(new ServiceError(ErrorKind.Validation, "Invalid tag", err!));
            }
            normTag = normTags[0];
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        if (missionId.HasValue && !await PostgresHelpers.MissionExistsAsync(conn, null, missionId.Value, ct))
        {
            return ServiceResult<MessagePollResponse>.Fail(new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId.Value} was not found."));
        }

        long latestSeq;
        await using (var seqCmd = new NpgsqlCommand("""
            SELECT COALESCE(MAX(change_seq), 0)
            FROM communications.messages
            WHERE ($1::uuid IS NULL OR mission_id = $1)
            """, conn))
        {
            seqCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)missionId ?? DBNull.Value });
            latestSeq = Convert.ToInt64(await seqCmd.ExecuteScalarAsync(ct));
        }

        NpgsqlCommand cmd;
        if (isChangeSeqCursor)
        {
            cmd = new NpgsqlCommand("""
                SELECT id, mission_id, author_id, body, tags, metadata::text, revision, change_seq, is_quarantined, created_at, updated_at
                FROM communications.messages
                WHERE deleted_at IS NULL
                  AND ($1::uuid IS NULL OR mission_id = $1)
                  AND change_seq > $2
                  AND ($3::uuid IS NULL OR author_id = $3)
                  AND ($4::text IS NULL OR tags @> ARRAY[$4]::text[])
                  AND ($5::timestamptz IS NULL OR updated_at >= $5)
                ORDER BY change_seq ASC
                LIMIT $6
                """, conn);
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)missionId ?? DBNull.Value });
            cmd.Parameters.AddWithValue(afterChangeSeq);
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)authorId ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normTag ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)since ?? DBNull.Value });
            cmd.Parameters.AddWithValue(take + 1);
        }
        else
        {
            cmd = new NpgsqlCommand("""
                SELECT id, mission_id, author_id, body, tags, metadata::text, revision, change_seq, is_quarantined, created_at, updated_at
                FROM communications.messages
                WHERE deleted_at IS NULL
                  AND ($1::uuid IS NULL OR mission_id = $1)
                  AND ($2::uuid IS NULL OR author_id = $2)
                  AND ($3::text IS NULL OR tags @> ARRAY[$3]::text[])
                  AND ($4::timestamptz IS NULL OR updated_at >= $4)
                  AND (NOT $5 OR (created_at, id) < ($6, $7))
                ORDER BY created_at DESC, id DESC
                LIMIT $8
                """, conn);
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)missionId ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)authorId ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)normTag ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)since ?? DBNull.Value });
            cmd.Parameters.AddWithValue(isTimestampCursor);
            cmd.Parameters.AddWithValue(isTimestampCursor ? cursorTs : DateTimeOffset.UtcNow);
            cmd.Parameters.AddWithValue(isTimestampCursor ? cursorId : Guid.Empty);
            cmd.Parameters.AddWithValue(take + 1);
        }

        await using (cmd)
        {
            var items = new List<MessageDto>(take + 1);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Add(ReadMessage(reader));
            }

            var hasMore = items.Count > take;
            if (hasMore) items.RemoveAt(items.Count - 1);

            string? nextCursor;
            if (isChangeSeqCursor)
            {
                var maxSeenSeq = items.Count > 0 ? items[^1].ChangeSeq : afterChangeSeq;
                nextCursor = OpaqueCursor.EncodeChangeSeq(maxSeenSeq);
            }
            else if (hasMore && items.Count > 0)
            {
                nextCursor = OpaqueCursor.EncodeTimestampId(items[^1].CreatedAt, items[^1].Id);
            }
            else
            {
                nextCursor = null;
            }

            var pollCursor = OpaqueCursor.EncodeChangeSeq(items.Count > 0 ? items.Max(static x => x.ChangeSeq) : latestSeq);
            var basePath = missionId.HasValue ? $"/api/v1/missions/{missionId.Value}/messages" : "/admin/messages";
            var links = new List<LinkDto>
            {
                new(basePath, "self"),
                new($"{basePath}?cursor={Uri.EscapeDataString(pollCursor)}&limit={take}", "poll-next")
            };
            if (nextCursor is not null)
            {
                links.Add(new($"{basePath}?cursor={Uri.EscapeDataString(nextCursor)}&limit={take}", "next"));
            }

            return ServiceResult<MessagePollResponse>.Ok(new MessagePollResponse(missionId, items, nextCursor ?? pollCursor, latestSeq, hasMore, links));
        }
    }

    private static MessageDto ReadMessage(NpgsqlDataReader reader)
    {
        var id = reader.GetGuid(0);
        var missionId = reader.GetGuid(1);
        var authorId = reader.GetGuid(2);
        return new MessageDto(
            id,
            missionId,
            authorId,
            reader.GetString(3),
            reader.GetFieldValue<string[]>(4),
            PostgresHelpers.ParseJson(reader.GetString(5)),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetBoolean(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            PostgresHelpers.MessageLinks(missionId, id, authorId));
    }
}
