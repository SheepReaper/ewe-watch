using System.Net.Sockets;
using Npgsql;
using Platform.Postgres;

var connectionString = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal)
    ? args[0]
    : Environment.GetEnvironmentVariable("ConnectionStrings__ewewatch")
      ?? Environment.GetEnvironmentVariable("EWEWATCH_DB_CONNECTION")
      ?? throw new InvalidOperationException("No database connection string provided via args or ConnectionStrings__ewewatch.");

var dbPasswordFile = Environment.GetEnvironmentVariable("EWEWATCH_DB_PASSWORD_FILE") ?? "/run/secrets/db_app_password";
if (File.Exists(dbPasswordFile))
{
    var csb = new NpgsqlConnectionStringBuilder(connectionString)
    {
        Password = File.ReadAllText(dbPasswordFile).Trim()
    };
    connectionString = csb.ConnectionString;
}

var checkOnly = args.Contains("--check", StringComparer.OrdinalIgnoreCase);
var maxAttempts = int.TryParse(Environment.GetEnvironmentVariable("EWEWATCH_MIGRATION_MAX_ATTEMPTS"), out var parsedAttempts) && parsedAttempts > 0
    ? parsedAttempts
    : 1;

for (var attempt = 1; ; attempt++)
{
    try
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var migrator = new SchemaMigrator(dataSource);

        if (checkOnly)
        {
            var (ok, current, reason) = await migrator.CheckCompatibilityAsync();
            Console.WriteLine($"Schema check: compatible={ok}, version={current}, expected={SchemaMigrator.ExpectedSchemaVersion}, reason={reason ?? "none"}");
            return ok ? 0 : 1;
        }

        var applied = await migrator.MigrateAsync();
        var (isCompatible, currentVersion, compatibilityReason) = await migrator.CheckCompatibilityAsync();
        Console.WriteLine($"Applied {applied} migration(s). Current schema version={currentVersion}, compatible={isCompatible}");
        return isCompatible ? 0 : 1;
    }
    catch (Exception ex) when (attempt < maxAttempts && (ex is NpgsqlException or SocketException or TimeoutException))
    {
        Console.WriteLine($"Migration attempt {attempt}/{maxAttempts} deferred ({ex.Message}); retrying in 2s...");
        await Task.Delay(TimeSpan.FromSeconds(2));
    }
}
