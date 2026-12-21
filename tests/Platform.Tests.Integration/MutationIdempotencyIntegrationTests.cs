using System.Security.Cryptography;

using Npgsql;

using Platform.Contracts;
using Platform.Core;
using Platform.Postgres;

using Xunit;

namespace Platform.Tests.Integration;

public sealed class MutationIdempotencyIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task ConcurrentDuplicate_AtomicallyReplaysMutationAndAudit()
    {
        var executor = new MutationIdempotencyExecutor(fixture.DataSource);
        var request = NewRequest();
        var missionId = Guid.NewGuid();
        var calls = 0;

        async Task<ServiceResult<string>> Mutate(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            await InsertMissionAndAuditAsync(connection, transaction, missionId, ct);
            await Task.Delay(100, ct);
            return ServiceResult<string>.Ok(missionId.ToString());
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => executor.ExecuteAsync(
            request, PlatformJsonSerializerContext.Default.String, Allow, Mutate, CancellationToken.None)));
        Assert.All(results, result => Assert.Equal(missionId.ToString(), result.Value));
        Assert.Equal(1, calls);
        Assert.Equal((1L, 1L), await CountMissionAndAuditAsync(missionId));

        var changed = request with { RequestFingerprint = RandomNumberGenerator.GetBytes(32) };
        var conflict = await executor.ExecuteAsync(changed, PlatformJsonSerializerContext.Default.String, Allow, Mutate, CancellationToken.None);
        Assert.Equal(ErrorKind.Conflict, conflict.Error!.Kind);
        Assert.Equal(1, calls);

        var denied = await executor.ExecuteAsync(request, PlatformJsonSerializerContext.Default.String,
            static (_, _, _) => Task.FromResult<ServiceError?>(new(ErrorKind.Forbidden, "Forbidden", "Access revoked.")),
            Mutate, CancellationToken.None);
        Assert.Equal(ErrorKind.Forbidden, denied.Error!.Kind);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task MutationException_RollsBackBusinessDataAuditAndReservation()
    {
        var executor = new MutationIdempotencyExecutor(fixture.DataSource);
        var request = NewRequest();
        var missionId = Guid.NewGuid();
        async Task<ServiceResult<string>> Fail(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
        {
            await InsertMissionAndAuditAsync(connection, transaction, missionId, ct);
            throw new InvalidOperationException("Simulated failure before commit.");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(
            request, PlatformJsonSerializerContext.Default.String, Allow, Fail, CancellationToken.None));
        Assert.Equal((0L, 0L), await CountMissionAndAuditAsync(missionId));

        async Task<ServiceResult<string>> Succeed(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
        {
            await InsertMissionAndAuditAsync(connection, transaction, missionId, ct);
            return ServiceResult<string>.Ok(missionId.ToString());
        }
        var retried = await executor.ExecuteAsync(request, PlatformJsonSerializerContext.Default.String, Allow, Succeed, CancellationToken.None);
        Assert.Equal(missionId.ToString(), retried.Value);
        Assert.Equal((1L, 1L), await CountMissionAndAuditAsync(missionId));
    }

    [Fact]
    public async Task LostDatabaseSession_RollsBackMutationAndAllowsRetry()
    {
        var executor = new MutationIdempotencyExecutor(fixture.DataSource);
        var request = NewRequest();
        var missionId = Guid.NewGuid();

        async Task<ServiceResult<string>> Disconnect(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
        {
            await InsertMissionAndAuditAsync(connection, transaction, missionId, ct);
            await using var pidCommand = new NpgsqlCommand("SELECT pg_backend_pid()", connection, transaction);
            var pid = (int)(await pidCommand.ExecuteScalarAsync(ct))!;
            await using var terminate = fixture.DataSource.CreateCommand("SELECT pg_terminate_backend($1)");
            terminate.Parameters.AddWithValue(pid);
            Assert.Equal(true, await terminate.ExecuteScalarAsync(ct));
            return ServiceResult<string>.Ok(missionId.ToString());
        }

        var failure = await Record.ExceptionAsync(() => executor.ExecuteAsync(
            request, PlatformJsonSerializerContext.Default.String, Allow, Disconnect, CancellationToken.None));
        Assert.IsAssignableFrom<NpgsqlException>(failure);
        Assert.Equal((0L, 0L), await CountMissionAndAuditAsync(missionId));

        async Task<ServiceResult<string>> Succeed(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
        {
            await InsertMissionAndAuditAsync(connection, transaction, missionId, ct);
            return ServiceResult<string>.Ok(missionId.ToString());
        }
        var retried = await executor.ExecuteAsync(request, PlatformJsonSerializerContext.Default.String, Allow, Succeed, CancellationToken.None);
        Assert.Equal(missionId.ToString(), retried.Value);
        Assert.Equal((1L, 1L), await CountMissionAndAuditAsync(missionId));
    }

    [Fact]
    public async Task OversizedReplayResult_RollsBackMutation()
    {
        var executor = new MutationIdempotencyExecutor(fixture.DataSource);
        var missionId = Guid.NewGuid();
        async Task<ServiceResult<string>> Mutate(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
        {
            await InsertMissionAndAuditAsync(connection, transaction, missionId, ct);
            return ServiceResult<string>.Ok(new string('x', 262144));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(
            NewRequest(), PlatformJsonSerializerContext.Default.String, Allow, Mutate, CancellationToken.None));
        Assert.Equal((0L, 0L), await CountMissionAndAuditAsync(missionId));
    }

    [Fact]
    public async Task Keys_AreScopedAndBecomeReusableAfterRetention()
    {
        var executor = new MutationIdempotencyExecutor(fixture.DataSource);
        var request = NewRequest();
        var calls = 0;
        Task<ServiceResult<string>> Mutate(NpgsqlConnection _, NpgsqlTransaction __, CancellationToken ___) =>
            Task.FromResult(ServiceResult<string>.Ok(Interlocked.Increment(ref calls).ToString()));

        var first = await executor.ExecuteAsync(request, PlatformJsonSerializerContext.Default.String, Allow, Mutate, CancellationToken.None);
        var same = await executor.ExecuteAsync(request, PlatformJsonSerializerContext.Default.String, Allow, Mutate, CancellationToken.None);
        var otherPrincipal = await executor.ExecuteAsync(
            request with { PrincipalId = Guid.NewGuid() }, PlatformJsonSerializerContext.Default.String, Allow, Mutate, CancellationToken.None);
        var otherOperation = await executor.ExecuteAsync(
            request with { Operation = "other" }, PlatformJsonSerializerContext.Default.String, Allow, Mutate, CancellationToken.None);
        Assert.Equal("1", first.Value);
        Assert.Equal("1", same.Value);
        Assert.Equal("2", otherPrincipal.Value);
        Assert.Equal("3", otherOperation.Value);

        await using (var expire = fixture.DataSource.CreateCommand("""
            UPDATE operations.mutation_idempotency SET expires_at = now() - interval '1 second'
            WHERE principal_kind = $1 AND principal_id = $2 AND operation = $3 AND idempotency_key = $4
            """))
        {
            expire.Parameters.AddWithValue(request.PrincipalKind);
            expire.Parameters.AddWithValue(request.PrincipalId);
            expire.Parameters.AddWithValue(request.Operation);
            expire.Parameters.AddWithValue(request.Key);
            await expire.ExecuteNonQueryAsync();
        }
        var afterExpiry = await executor.ExecuteAsync(request, PlatformJsonSerializerContext.Default.String, Allow, Mutate, CancellationToken.None);
        Assert.Equal("4", afterExpiry.Value);
    }

    private static MutationIdempotency NewRequest() =>
        new("agent", Guid.NewGuid(), "test-operation", Guid.NewGuid().ToString("N"), RandomNumberGenerator.GetBytes(32));

    private static Task<ServiceError?> Allow(NpgsqlConnection _, NpgsqlTransaction __, CancellationToken ___) =>
        Task.FromResult<ServiceError?>(null);

    private static async Task InsertMissionAndAuditAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid missionId, CancellationToken ct)
    {
        await using var mission = new NpgsqlCommand("""
            INSERT INTO operations.missions
                (id, title, statement, scope, boundaries, evidence_expectations, created_at, updated_at)
            VALUES ($1, 'Idempotency test', 'Statement', 'Scope', 'Boundaries', 'Evidence', now(), now())
            """, connection, transaction);
        mission.Parameters.AddWithValue(missionId);
        await mission.ExecuteNonQueryAsync(ct);

        await using var audit = new NpgsqlCommand("""
            INSERT INTO operations.operator_audit
                (id, operator_id, action, target_type, target_id, reason, occurred_at)
            VALUES ($1, $2, 'test', 'mission', $3, 'test', now())
            """, connection, transaction);
        audit.Parameters.AddWithValue(Guid.NewGuid());
        audit.Parameters.AddWithValue(Guid.NewGuid());
        audit.Parameters.AddWithValue(missionId.ToString());
        await audit.ExecuteNonQueryAsync(ct);
    }

    private async Task<(long Missions, long Audits)> CountMissionAndAuditAsync(Guid missionId)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            SELECT (SELECT count(*) FROM operations.missions WHERE id = $1),
                   (SELECT count(*) FROM operations.operator_audit WHERE target_id = $2)
            """);
        command.Parameters.AddWithValue(missionId);
        command.Parameters.AddWithValue(missionId.ToString());
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
}
