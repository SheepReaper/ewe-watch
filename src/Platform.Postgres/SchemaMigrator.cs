using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Platform.Postgres;

public sealed class SchemaMigrator(NpgsqlDataSource dataSource)
{
    private const long MigrationAdvisoryLockKey = 78349102001L;
    public const int ExpectedSchemaVersion = 4;

    private readonly NpgsqlDataSource _dataSource = dataSource;

    internal sealed record AppliedMigrationRow(int Version, string Checksum);

    public static IReadOnlyList<(int Version, string Name, string Sql, string Checksum)> LoadEmbeddedMigrations()
    {
        var assembly = typeof(SchemaMigrator).Assembly;
        var names = assembly.GetManifestResourceNames()
            .Where(static n => n.StartsWith("Platform.Postgres.Sql.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        var list = new List<(int, string, string, string)>(names.Length);
        foreach (var resName in names)
        {
            var fileName = resName["Platform.Postgres.Sql.".Length..];
            var underscoreIdx = fileName.IndexOf('_');
            if (underscoreIdx <= 0 || !int.TryParse(fileName[..underscoreIdx], out var version))
            {
                throw new InvalidOperationException($"Invalid migration filename: {fileName}");
            }

            using var stream = assembly.GetManifestResourceStream(resName)
                ?? throw new InvalidOperationException($"Missing embedded resource: {resName}");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var sql = reader.ReadToEnd();
            var checksum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
            list.Add((version, fileName, sql, checksum));
        }

        return list;
    }

    public async Task<int> MigrateAsync(CancellationToken ct = default)
    {
        var migrations = LoadEmbeddedMigrations();
        await using var conn = await _dataSource.OpenConnectionAsync(ct);

        await conn.ExecuteAsync(
            "SELECT pg_advisory_lock(@key)",
            new { key = MigrationAdvisoryLockKey, ct });

        try
        {
#pragma warning disable DAP018 // Dapper.AOT intercepts CancellationToken via CommandFactory<CancellationToken>
            await conn.ExecuteAsync("""
                CREATE SCHEMA IF NOT EXISTS operations;
                CREATE TABLE IF NOT EXISTS operations.schema_migrations (
                    version INTEGER PRIMARY KEY,
                    name TEXT NOT NULL,
                    checksum TEXT NOT NULL,
                    applied_at TIMESTAMPTZ NOT NULL DEFAULT now()
                );
                """,
                ct);

            var appliedRows = await conn.QueryAsync<AppliedMigrationRow>(
                "SELECT version AS Version, checksum AS Checksum FROM operations.schema_migrations ORDER BY version",
                ct);
#pragma warning restore DAP018
            var applied = appliedRows.ToDictionary(static r => r.Version, static r => r.Checksum);

            var appliedCount = 0;
            foreach (var (version, name, sql, checksum) in migrations)
            {
                if (applied.TryGetValue(version, out var existingChecksum))
                {
                    if (!string.Equals(existingChecksum, checksum, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Migration {version} ({name}) checksum mismatch. Expected {checksum}, found {existingChecksum}.");
                    }
                    continue;
                }

                await using var tx = await conn.BeginTransactionAsync(ct);
                await using (var execCmd = new NpgsqlCommand(sql, conn, tx))
                {
                    await execCmd.ExecuteNonQueryAsync(ct);
                }

                await conn.ExecuteAsync("""
                    INSERT INTO operations.schema_migrations (version, name, checksum, applied_at)
                    VALUES (@version, @name, @checksum, now())
                    """,
                    new { version, name, checksum, ct },
                    transaction: tx);

                await tx.CommitAsync(ct);
                appliedCount++;
            }

            return appliedCount;
        }
        finally
        {
            await conn.ExecuteAsync(
                "SELECT pg_advisory_unlock(@key)",
                new { key = MigrationAdvisoryLockKey });
        }
    }

    public async Task<(bool IsCompatible, int CurrentVersion, string? Reason)> CheckCompatibilityAsync(CancellationToken ct = default)
    {
        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync(ct);
#pragma warning disable DAP018 // Dapper.AOT intercepts CancellationToken via CommandFactory<CancellationToken>
            var current = await conn.ExecuteScalarAsync<int>("""
                SELECT COALESCE(MAX(version), 0)
                FROM operations.schema_migrations
                """,
                ct);
#pragma warning restore DAP018
            if (current < ExpectedSchemaVersion)
            {
                return (false, current, $"Database schema version {current} is behind expected {ExpectedSchemaVersion}.");
            }
            if (current > ExpectedSchemaVersion)
            {
                return (false, current, $"Database schema version {current} is newer than application expected {ExpectedSchemaVersion}.");
            }
            return (true, current, null);
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }
}
