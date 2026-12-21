namespace Platform.Api.Endpoints;

public static class OutputCachePolicies
{
    public const string StaticDiscovery = "StaticDiscovery";
    public const string Mission = "Mission";

    public static void AddStaticCacheControl(HttpContext http, int maxAgeSeconds = 300) =>
        http.Response.Headers.CacheControl = $"public, max-age={maxAgeSeconds}";

    public static IServiceCollection AddEweWatchOutputCache(this IServiceCollection services)
    {
        services.AddSingleton<MissionGenerationOutputCachePolicy>();
        services.AddOutputCache(static options =>
        {
            options.SizeLimit = 32 * 1024 * 1024;

            options.AddPolicy(StaticDiscovery, static policy => policy
                .Expire(TimeSpan.FromMinutes(15))
                .SetVaryByQuery([]));
            options.AddPolicy(Mission, static policy => policy
                .Expire(TimeSpan.FromHours(6))
                .SetVaryByHeader("Accept")
                .AddPolicy<MissionGenerationOutputCachePolicy>());
        });
        return services;
    }
}
