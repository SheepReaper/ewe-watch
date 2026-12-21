using System.Security.Cryptography;

using Npgsql;

namespace Platform.Api.Auth;

public enum RegistrationAttemptStatus
{
    Reserved,
    Pending,
    Completed,
    Mismatched
}

public sealed record RegistrationAttempt(RegistrationAttemptStatus Status, Guid AttemptId);

public sealed class RegistrationAttempts(NpgsqlDataSource dataSource)
{
    public async Task<RegistrationAttempt> ReserveAsync(string key, byte[] fingerprint, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using (var cleanup = new NpgsqlCommand("""
            DELETE FROM identity.registration_attempts
            WHERE ctid IN (
                SELECT ctid FROM identity.registration_attempts
                WHERE expires_at <= clock_timestamp()
                ORDER BY expires_at
                LIMIT 100
                FOR UPDATE SKIP LOCKED
            )
            """, connection))
        {
            await cleanup.ExecuteNonQueryAsync(ct);
        }

        await using var transaction = await connection.BeginTransactionAsync(ct);
        var attemptId = Guid.NewGuid();
        await using var reserve = new NpgsqlCommand("""
            INSERT INTO identity.registration_attempts
                (idempotency_key, attempt_id, request_fingerprint, state, expires_at)
            VALUES ($1, $2, $3, 'pending', clock_timestamp() + interval '24 hours')
            ON CONFLICT (idempotency_key) DO UPDATE
                SET attempt_id = EXCLUDED.attempt_id,
                    request_fingerprint = EXCLUDED.request_fingerprint,
                    state = EXCLUDED.state,
                    expires_at = EXCLUDED.expires_at
                WHERE identity.registration_attempts.expires_at <= clock_timestamp()
            RETURNING attempt_id
            """, connection, transaction);
        reserve.Parameters.AddWithValue(key);
        reserve.Parameters.AddWithValue(attemptId);
        reserve.Parameters.AddWithValue(fingerprint);
        if (await reserve.ExecuteScalarAsync(ct) is Guid)
        {
            await transaction.CommitAsync(ct);
            return new(RegistrationAttemptStatus.Reserved, attemptId);
        }

        await using var read = new NpgsqlCommand("""
            SELECT attempt_id, request_fingerprint, state
            FROM identity.registration_attempts
            WHERE idempotency_key = $1
            FOR UPDATE
            """, connection, transaction);
        read.Parameters.AddWithValue(key);
        await using var reader = await read.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("The registration reservation disappeared during acquisition.");

        var existingId = reader.GetGuid(0);
        var existingFingerprint = reader.GetFieldValue<byte[]>(1);
        var state = reader.GetString(2);
        var status = !CryptographicOperations.FixedTimeEquals(fingerprint, existingFingerprint)
            ? RegistrationAttemptStatus.Mismatched
            : state == "completed" ? RegistrationAttemptStatus.Completed : RegistrationAttemptStatus.Pending;
        await reader.DisposeAsync();
        await transaction.CommitAsync(ct);
        return new(status, existingId);
    }

    public async Task CompleteAsync(
        string key, Guid attemptId, string issuer, string clientId, string clientName, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using (var update = new NpgsqlCommand("""
            UPDATE identity.registration_attempts
            SET state = 'completed', expires_at = clock_timestamp() + interval '24 hours'
            WHERE idempotency_key = $1 AND attempt_id = $2 AND state = 'pending'
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(key);
            update.Parameters.AddWithValue(attemptId);
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("The registration reservation is no longer current.");
        }

        await using (var name = new NpgsqlCommand("""
            INSERT INTO identity.registered_client_names (issuer, client_id, client_name)
            VALUES ($1, $2, $3)
            ON CONFLICT (issuer, client_id) DO UPDATE SET client_name = EXCLUDED.client_name
            """, connection, transaction))
        {
            name.Parameters.AddWithValue(issuer);
            name.Parameters.AddWithValue(clientId);
            name.Parameters.AddWithValue(clientName);
            await name.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

}
