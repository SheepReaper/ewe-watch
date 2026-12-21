using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Npgsql;

using Platform.Core;

namespace Platform.Postgres;

public sealed class MutationIdempotencyExecutor(NpgsqlDataSource dataSource)
{
    private const int MaxResponseBytes = 262144;

    public async Task<ServiceResult<T>> ExecuteAsync<T>(
        MutationIdempotency request,
        JsonTypeInfo<T> responseType,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<ServiceError?>> authorize,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<ServiceResult<T>>> mutate,
        CancellationToken ct,
        Func<NpgsqlConnection, NpgsqlTransaction, T, CancellationToken, Task<ServiceError?>>? authorizeReplay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PrincipalKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Operation);
        if (!Idempotency.IsValidKey(request.Key))
            throw new ArgumentException("The idempotency key must be 1..128 visible ASCII characters without commas.", nameof(request));
        if (request.RequestFingerprint.Length != 32)
            throw new ArgumentException("The request fingerprint must be 32 bytes.", nameof(request));

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        if (Random.Shared.Next(64) == 0)
        {
            await using var cleanup = new NpgsqlCommand("""
                DELETE FROM operations.mutation_idempotency
                WHERE ctid IN (
                    SELECT ctid FROM operations.mutation_idempotency
                    WHERE expires_at <= clock_timestamp()
                    ORDER BY expires_at
                    LIMIT 100
                    FOR UPDATE SKIP LOCKED
                )
                """, connection);
            await cleanup.ExecuteNonQueryAsync(ct);
        }

        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (await authorize(connection, transaction, ct) is { } authorizationError)
            return ServiceResult<T>.Fail(authorizationError);

        await using var reserve = new NpgsqlCommand("""
            INSERT INTO operations.mutation_idempotency
                (principal_kind, principal_id, operation, idempotency_key, request_fingerprint, response, expires_at)
            VALUES ($1, $2, $3, $4, $5, NULL, clock_timestamp() + interval '24 hours')
            ON CONFLICT (principal_kind, principal_id, operation, idempotency_key) DO UPDATE
                SET request_fingerprint = EXCLUDED.request_fingerprint,
                    response = NULL,
                    expires_at = EXCLUDED.expires_at
                WHERE operations.mutation_idempotency.expires_at <= clock_timestamp()
            RETURNING 1
            """, connection, transaction);
        AddIdentityParameters(reserve, request);
        reserve.Parameters.AddWithValue(request.RequestFingerprint);
        if (await reserve.ExecuteScalarAsync(ct) is null)
        {
            await using var read = new NpgsqlCommand("""
                SELECT request_fingerprint, response
                FROM operations.mutation_idempotency
                WHERE principal_kind = $1 AND principal_id = $2 AND operation = $3 AND idempotency_key = $4
                FOR UPDATE
                """, connection, transaction);
            AddIdentityParameters(read, request);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException("The idempotency record disappeared during acquisition.");
            var matches = CryptographicOperations.FixedTimeEquals(request.RequestFingerprint, reader.GetFieldValue<byte[]>(0));
            if (!matches)
                return ServiceResult<T>.Fail(new ServiceError(
                    ErrorKind.Conflict, "Idempotency key conflict", "This key was already used with a different request."));
            if (reader.IsDBNull(1))
                throw new InvalidOperationException("A committed idempotency record has no response.");
            var result = JsonSerializer.Deserialize(reader.GetFieldValue<byte[]>(1), responseType)
                ?? throw new InvalidOperationException("The stored idempotency response is null.");
            await reader.DisposeAsync();
            if (authorizeReplay is not null && await authorizeReplay(connection, transaction, result, ct) is { } replayError)
                return ServiceResult<T>.Fail(replayError);
            await transaction.CommitAsync(ct);
            return ServiceResult<T>.Ok(result);
        }

        var outcome = await mutate(connection, transaction, ct);
        if (!outcome.IsSuccess)
            return outcome;

        var response = JsonSerializer.SerializeToUtf8Bytes(outcome.Value!, responseType);
        if (response.Length > MaxResponseBytes)
            throw new InvalidOperationException("The idempotency response exceeds the storage limit.");

        await using var complete = new NpgsqlCommand("""
            UPDATE operations.mutation_idempotency
            SET response = $5, expires_at = clock_timestamp() + interval '24 hours'
            WHERE principal_kind = $1 AND principal_id = $2 AND operation = $3 AND idempotency_key = $4
            """, connection, transaction);
        AddIdentityParameters(complete, request);
        complete.Parameters.AddWithValue(response);
        if (await complete.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("The idempotency reservation is no longer current.");
        await transaction.CommitAsync(ct);
        return outcome;
    }

    private static void AddIdentityParameters(NpgsqlCommand command, MutationIdempotency request)
    {
        command.Parameters.AddWithValue(request.PrincipalKind);
        command.Parameters.AddWithValue(request.PrincipalId);
        command.Parameters.AddWithValue(request.Operation);
        command.Parameters.AddWithValue(request.Key);
    }
}
