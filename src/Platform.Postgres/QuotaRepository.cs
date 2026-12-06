using Dapper;
using Npgsql;
using Platform.Core;

namespace Platform.Postgres;

public sealed class QuotaRepository(NpgsqlDataSource dataSource, QuotaOptions options) : IQuotaService
{
    private readonly NpgsqlDataSource _dataSource = dataSource;
    private readonly QuotaOptions _options = options;

    internal sealed record QuotaRow(long RequestCount, long WorkUnits);

    public async Task<ServiceResult<bool>> TryConsumeAsync(
        string bucketKey,
        long maxRequests,
        long maxWorkUnits,
        long workUnits,
        CancellationToken ct)
    {
        var windowSeconds = Math.Max(1, _options.WindowSeconds);
        var now = DateTimeOffset.UtcNow;
        var windowTicks = TimeSpan.FromSeconds(windowSeconds).Ticks;
        var alignedWindow = new DateTimeOffset(now.UtcTicks / windowTicks * windowTicks, TimeSpan.Zero);
        var retryAfter = Math.Max(1, (int)Math.Ceiling((alignedWindow.AddSeconds(windowSeconds) - now).TotalSeconds));

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleAsync<QuotaRow>("""
            INSERT INTO operations.rate_quotas (bucket_key, window_start, request_count, work_units)
            VALUES (@bucketKey, @alignedWindow, 1, @workUnits)
            ON CONFLICT (bucket_key) DO UPDATE
                SET window_start = CASE
                        WHEN operations.rate_quotas.window_start < @alignedWindow THEN @alignedWindow
                        ELSE operations.rate_quotas.window_start
                    END,
                    request_count = CASE
                        WHEN operations.rate_quotas.window_start < @alignedWindow THEN 1
                        ELSE operations.rate_quotas.request_count + 1
                    END,
                    work_units = CASE
                        WHEN operations.rate_quotas.window_start < @alignedWindow THEN @workUnits
                        ELSE operations.rate_quotas.work_units + @workUnits
                    END
            RETURNING request_count AS RequestCount, work_units AS WorkUnits
            """,
            new { bucketKey, alignedWindow, workUnits, ct });

        if (row.RequestCount > maxRequests || row.WorkUnits > maxWorkUnits)
        {
            return ServiceResult<bool>.Fail(new ServiceError(
                ErrorKind.RateLimited,
                "Quota exceeded",
                $"Rate or work quota exceeded for bucket '{bucketKey}'. Retry after {retryAfter}s.",
                RetryAfterSeconds: retryAfter));
        }

        return ServiceResult<bool>.Ok(true);
    }

    public async Task<bool> TryRecordDPoPJtiAsync(string jtiHash, DateTimeOffset expiresAt, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var inserted = await conn.QuerySingleOrDefaultAsync<string?>("""
            WITH purged AS (
                DELETE FROM identity.dpop_replay_jtis
                WHERE expires_at < now()
            )
            INSERT INTO identity.dpop_replay_jtis (jti_hash, expires_at)
            VALUES (@jtiHash, @expiresAt)
            ON CONFLICT (jti_hash) DO NOTHING
            RETURNING jti_hash
            """,
            new { jtiHash, expiresAt, ct });

        return inserted is not null;
    }
}
