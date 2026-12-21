using System.Globalization;

using Microsoft.AspNetCore.OutputCaching;

using Npgsql;

namespace Platform.Api.Endpoints;

public sealed class MissionGenerationOutputCachePolicy(NpgsqlDataSource dataSource, IConfiguration configuration) : IOutputCachePolicy
{
    public async ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        if (!configuration.GetValue("OutputCache:MissionEnabled", true))
        {
            context.AllowCacheLookup = false;
            context.AllowCacheStorage = false;
            return;
        }

        if (!context.AllowCacheLookup && !context.AllowCacheStorage)
            return;

        if (context.HttpContext.Request.Headers.ContainsKey("If-None-Match"))
        {
            context.AllowCacheLookup = false;
            context.AllowCacheStorage = false;
            return;
        }

        await using var command = dataSource.CreateCommand("""
            SELECT generation, pg_postmaster_start_time()
            FROM operations.mission_cache_generation WHERE singleton
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The mission cache generation is missing.");

        context.CacheVaryByRules.VaryByValues["mission-generation"] = string.Create(
            CultureInfo.InvariantCulture, $"{reader.GetDateTime(1).Ticks}:{reader.GetInt64(0)}");
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        if (configuration.GetValue<bool>("OutputCache:BenchmarkCacheHeader"))
            context.HttpContext.Response.Headers["X-EweWatch-Benchmark-Cache"] = "hit";
        return ValueTask.CompletedTask;
    }

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
