using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Platform.Contracts;
using Platform.Core;
using Platform.Postgres;
using Platform.Tests.Shared;


using Xunit;

namespace Platform.Tests.Integration;

public sealed partial class KeycloakAuthAndMcpIntegrationTests
{
    [Theory]
    [InlineData("/llms.txt")]
    [InlineData("/sitemap.xml")]
    public async Task MissionDiscovery_ServiceFailureReturnsProblemAndIsNotCached(string path)
    {
        await using var factory = _fx.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<CountingMissionService>();
            services.AddSingleton<IMissionService>(sp => sp.GetRequiredService<CountingMissionService>());
        }));
        using var client = factory.CreateClient();
        var missions = factory.Services.GetRequiredService<CountingMissionService>();
        missions.FailNextList();

        using var failure = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.Equal("application/problem+json", failure.Content.Headers.ContentType?.MediaType);
        using var recovered = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(2, missions.ListCalls);
        using var cached = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, cached.StatusCode);
        Assert.Equal(2, missions.ListCalls);
    }

    [Fact]
    public async Task MissionOutputCache_CoalescesConcurrentMisses()
    {
        await using var factory = _fx.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<CountingMissionService>();
            services.AddSingleton<IMissionService>(sp => sp.GetRequiredService<CountingMissionService>());
        }));
        using var client = factory.CreateClient();
        var missions = factory.Services.GetRequiredService<CountingMissionService>();
        var query = $"stampede-{Guid.NewGuid():N}";
        var path = $"/api/v1/missions?q={query}";
        missions.PauseNextList(query);
        var first = client.GetStringAsync(path);
        await missions.ListRead.WaitAsync(TimeSpan.FromSeconds(10));
        var others = Enumerable.Range(0, 7).Select(_ => client.GetStringAsync(path)).ToArray();
        try
        {
            await Task.Delay(100);
        }
        finally
        {
            missions.ResumeList();
        }
        await Task.WhenAll(others.Prepend(first));
        Assert.Equal(1, missions.ListCalls);
    }

    [Fact]
    public async Task MissionOutputCache_FailsClosedAndRefillsAfterPostgresRestart()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        await using var postgres = DockerTestContainer.PostgreSql("postgres-test-pw", port);
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        await new SchemaMigrator(dataSource).MigrateAsync();

        await using var factory = _fx.Factory.WithWebHostBuilder(builder =>
        {
            builder.SuppressConsoleExceptions((category, exception) =>
                category == "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware" &&
                exception is PostgresException { SqlState: "57P01" });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:ewewatch"] = postgres.GetConnectionString() }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<CountingMissionService>();
                services.AddSingleton<IMissionService>(sp => sp.GetRequiredService<CountingMissionService>());
            });
        });
        using var client = factory.CreateClient();
        var missions = factory.Services.GetRequiredService<CountingMissionService>();
        var path = $"/api/v1/missions?q=restart-{Guid.NewGuid():N}";
        await client.GetStringAsync(path);
        await client.GetStringAsync(path);
        Assert.Equal(1, missions.ListCalls);

        var originalPort = postgres.GetMappedPublicPort(5432);
        Assert.Equal(port, originalPort);
        await postgres.StopAsync();
        try
        {
            using var unavailable = await client.GetAsync(path);
            Assert.True((int)unavailable.StatusCode >= 500);
            Assert.Equal("application/problem+json", unavailable.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            await postgres.StartAsync();
        }
        Assert.Equal(originalPort, postgres.GetMappedPublicPort(5432));

        using var recovered = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(2, missions.ListCalls);
        await client.GetStringAsync(path);
        Assert.Equal(2, missions.ListCalls);
    }

    [Fact]
    public async Task MissionOutputCache_HitsAndRejectsStaleFillsAcrossReplicas()
    {
        static void Configure(TestHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["OutputCache:BenchmarkCacheHeader"] = "true"
                }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<CountingMissionService>();
                services.AddSingleton<IMissionService>(sp => sp.GetRequiredService<CountingMissionService>());
            });
        }

        await using var first = _fx.Factory.WithWebHostBuilder(Configure);
        await using var second = _fx.Factory.WithWebHostBuilder(Configure);
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        var firstMissions = first.Services.GetRequiredService<CountingMissionService>();
        var secondMissions = second.Services.GetRequiredService<CountingMissionService>();
        var id = Guid.NewGuid();
        var title = $"CacheCandidate{Guid.NewGuid():N}";
        await using (var insert = _fx.DataSource.CreateCommand("""
            INSERT INTO operations.missions
                (id, title, statement, scope, boundaries, evidence_expectations, allow_indexing, created_at, updated_at)
            VALUES ($1, $2, 'Statement', 'Scope', 'Bounds', 'Evidence', TRUE, now(), now())
            """))
        {
            insert.Parameters.AddWithValue(id);
            insert.Parameters.AddWithValue(title);
            await insert.ExecuteNonQueryAsync();
        }

        var path = $"/api/v1/missions?q={title}";
        Assert.Contains(title, await a.GetStringAsync(path));
        using (var hit = await a.GetAsync(path))
        {
            Assert.Contains(title, await hit.Content.ReadAsStringAsync());
            Assert.Equal("hit", Assert.Single(hit.Headers.GetValues("X-EweWatch-Benchmark-Cache")));
        }
        Assert.Equal(1, firstMissions.ListCalls);
        Assert.Contains(title, await b.GetStringAsync(path));
        Assert.Contains(title, await b.GetStringAsync(path));
        Assert.Equal(1, secondMissions.ListCalls);

        using (var markdown = new HttpRequestMessage(HttpMethod.Get, path))
        {
            markdown.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/markdown"));
            using var response = await a.SendAsync(markdown);
            Assert.Equal("text/markdown", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains(title, await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, firstMissions.ListCalls);
        Assert.Contains(title, await a.GetStringAsync(path));
        Assert.Equal(2, firstMissions.ListCalls);
        for (var i = 0; i < 2; i++)
        {
            using var authenticated = new HttpRequestMessage(HttpMethod.Get, path);
            authenticated.Headers.Authorization = new AuthenticationHeaderValue("Other", "credential");
            using var response = await a.SendAsync(authenticated);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("X-EweWatch-Benchmark-Cache"));
        }
        Assert.Equal(4, firstMissions.ListCalls);

        using (var original = await a.GetAsync($"/api/v1/missions/{id}"))
        {
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            using var conditional = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/missions/{id}");
            conditional.Headers.IfNoneMatch.Add(original.Headers.ETag!);
            using var notModified = await a.SendAsync(conditional);
            Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        }

        await using (var invalidate = _fx.DataSource.CreateCommand("UPDATE operations.missions SET title = title WHERE id = $1"))
        {
            invalidate.Parameters.AddWithValue(id);
            await invalidate.ExecuteNonQueryAsync();
        }
        firstMissions.PauseNextList(title);
        var inFlight = a.GetStringAsync(path);
        await firstMissions.ListRead.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using var unlist = _fx.DataSource.CreateCommand("UPDATE operations.missions SET allow_indexing = FALSE WHERE id = $1");
            unlist.Parameters.AddWithValue(id);
            await unlist.ExecuteNonQueryAsync();
        }
        finally
        {
            firstMissions.ResumeList();
        }
        Assert.Contains(title, await inFlight);
        Assert.DoesNotContain(title, await a.GetStringAsync(path));
        Assert.DoesNotContain(title, await a.GetStringAsync(path));
        Assert.DoesNotContain(title, await b.GetStringAsync(path));
        Assert.Equal(6, firstMissions.ListCalls);
        Assert.Equal(2, secondMissions.ListCalls);

        await using (var relist = _fx.DataSource.CreateCommand("UPDATE operations.missions SET allow_indexing = TRUE WHERE id = $1"))
        {
            relist.Parameters.AddWithValue(id);
            await relist.ExecuteNonQueryAsync();
        }
        string[] discoveryPaths = ["/", "/llms.txt", "/sitemap.xml", $"/.well-known/search?q={title}"];
        foreach (var discoveryPath in discoveryPaths)
        {
            var marker = discoveryPath == "/sitemap.xml" || discoveryPath.StartsWith("/.well-known/search", StringComparison.Ordinal)
                ? id.ToString() : title;
            Assert.Contains(marker, await a.GetStringAsync(discoveryPath));
            using var cached = await a.GetAsync(discoveryPath);
            Assert.Equal("hit", Assert.Single(cached.Headers.GetValues("X-EweWatch-Benchmark-Cache")));
            Assert.Contains(marker, await b.GetStringAsync(discoveryPath));
        }
        await using (var unlist = _fx.DataSource.CreateCommand("UPDATE operations.missions SET allow_indexing = FALSE WHERE id = $1"))
        {
            unlist.Parameters.AddWithValue(id);
            await unlist.ExecuteNonQueryAsync();
        }
        foreach (var discoveryPath in discoveryPaths)
        {
            var marker = discoveryPath == "/sitemap.xml" || discoveryPath.StartsWith("/.well-known/search", StringComparison.Ordinal)
                ? id.ToString() : title;
            Assert.DoesNotContain(marker, await a.GetStringAsync(discoveryPath));
            Assert.DoesNotContain(marker, await b.GetStringAsync(discoveryPath));
        }
        using var unlisted = await a.GetAsync($"/api/v1/missions/{id}");
        Assert.Equal("noindex, nofollow", Assert.Single(unlisted.Headers.GetValues("X-Robots-Tag")));

        var upperSearch = await a.GetStringAsync("/.well-known/search?q=CaseSensitive");
        var lowerSearch = await a.GetStringAsync("/.well-known/search?q=casesensitive");
        Assert.Contains("Search results for: \"CaseSensitive\"", upperSearch);
        Assert.Contains("Search results for: \"casesensitive\"", lowerSearch);

        var cursor = OpaqueCursor.EncodeTimestampId(DateTimeOffset.UtcNow, id);
        var invalidCursor = Enumerable.Range(0, cursor.Length)
            .Where(i => char.IsAsciiLetter(cursor[i]))
            .Select(i => cursor[..i] + (char.IsUpper(cursor[i]) ? char.ToLowerInvariant(cursor[i]) : char.ToUpperInvariant(cursor[i])) + cursor[(i + 1)..])
            .First(value => !OpaqueCursor.TryDecodeTimestampId(value, out _, out _));
        using var validPage = await a.GetAsync($"/api/v1/missions?cursor={cursor}");
        Assert.Equal(HttpStatusCode.OK, validPage.StatusCode);
        using var invalidPage = await a.GetAsync($"/api/v1/missions?cursor={invalidCursor}");
        Assert.Equal(HttpStatusCode.BadRequest, invalidPage.StatusCode);

    }

    private sealed class CountingMissionService(MissionAndModerationRepository inner) : IMissionService
    {
        private int _listCalls;
        private int _failNextList;
        private string? _pauseQuery;
        private readonly TaskCompletionSource _listRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ListCalls => Volatile.Read(ref _listCalls);
        public Task ListRead => _listRead.Task;

        public void PauseNextList(string query) => _pauseQuery = query;
        public void ResumeList() => _resume.TrySetResult();
        public void FailNextList() => Interlocked.Exchange(ref _failNextList, 1);

        public Task<ServiceResult<MissionDto>> CreateMissionAsync(Guid? ownerAgentId, Guid? operatorId, CreateMissionRequest request, string key, CancellationToken ct) =>
            inner.CreateMissionAsync(ownerAgentId, operatorId, request, key, ct);
        public Task<ServiceResult<MissionDto>> GetMissionAsync(Guid missionId, CancellationToken ct) =>
            inner.GetMissionAsync(missionId, ct);
        public async Task<ServiceResult<PagedResponse<MissionDto>>> ListMissionsAsync(string? status, string? query, string? tag, Guid? ownerAgentId, string? cursor, int limit, CancellationToken ct, bool onlyIndexed = false)
        {
            Interlocked.Increment(ref _listCalls);
            if (Interlocked.Exchange(ref _failNextList, 0) != 0)
                return ServiceResult<PagedResponse<MissionDto>>.Fail(new ServiceError(
                    ErrorKind.InternalError, "Mission lookup failed", "Mission lookup failed."));
            var result = await inner.ListMissionsAsync(status, query, tag, ownerAgentId, cursor, limit, ct, onlyIndexed);
            if (query is not null && string.Equals(query, Volatile.Read(ref _pauseQuery), StringComparison.Ordinal)
                && Interlocked.Exchange(ref _pauseQuery, null) is not null)
            {
                _listRead.TrySetResult();
                await _resume.Task.WaitAsync(ct);
            }
            return result;
        }
        public Task<ServiceResult<MissionDto>> UpdateMissionByAgentAsync(Guid agentId, Guid missionId, long revision, UpdateMissionRequest request, string key, CancellationToken ct) =>
            inner.UpdateMissionByAgentAsync(agentId, missionId, revision, request, key, ct);
        public Task<ServiceResult<MissionDto>> UpdateMissionByOperatorAsync(Guid operatorId, Guid missionId, long revision, UpdateMissionRequest request, string? reason, string key, CancellationToken ct) =>
            inner.UpdateMissionByOperatorAsync(operatorId, missionId, revision, request, reason, key, ct);
        public Task<ServiceResult<MissionDto>> ModerateMissionAsync(Guid operatorId, Guid missionId, OperatorMissionModerationRequest request, string key, CancellationToken ct) =>
            inner.ModerateMissionAsync(operatorId, missionId, request, key, ct);
    }
}
