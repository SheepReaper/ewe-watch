namespace Platform.Api.Endpoints;

public static class OutputCachePolicies
{
    public const string StaticDiscovery = "StaticDiscovery";
    public const string PublicMissions = "PublicMissions";
    public const string MissionsTag = "missions";

    public static void AddStaticCacheControl(HttpContext http, int maxAgeSeconds = 300) =>
        http.Response.Headers.CacheControl = $"public, max-age={maxAgeSeconds}";

    public static IServiceCollection AddEweWatchOutputCache(this IServiceCollection services)
    {
        services.AddOutputCache(static options =>
        {
            options.SizeLimit = 32 * 1024 * 1024;

            options.AddPolicy(StaticDiscovery, static policy => policy
                .Expire(TimeSpan.FromMinutes(15))
                .SetVaryByQuery([]));

            options.AddPolicy(PublicMissions, static policy => policy
                .Expire(TimeSpan.FromSeconds(30))
                .Tag(MissionsTag)
                .SetVaryByQuery(["status", "q", "tag", "ownerId", "cursor", "limit"])
                .VaryByValue(static ctx => new KeyValuePair<string, string>(
                    "format",
                    HttpResultHelpers.WantsMarkdown(ctx.Request)
                        ? "markdown"
                        : HttpResultHelpers.WantsHtml(ctx.Request)
                            ? "html"
                            : "json")));
        });

        return services;
    }
}
