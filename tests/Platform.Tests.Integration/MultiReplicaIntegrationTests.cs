using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Platform.Api.Auth;
using Platform.Contracts;
using Platform.Core;
using Platform.Tests.Shared;

using Xunit;

namespace Platform.Tests.Integration;

public sealed partial class KeycloakAuthAndMcpIntegrationTests
{
    [Fact]
    public async Task AbuseReports_ReplayAcrossReplicas_AndReauthorize()
    {
        await using var first = _fx.Factory.WithWebHostBuilder(_ => { });
        await using var second = _fx.Factory.WithWebHostBuilder(_ => { });
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        using var authority = new HttpClient();
        using var registration = await a.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest($"report-idem-{Guid.NewGuid():N}", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var credentials = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(
            authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", credentials.ClientId, credentials.ClientSecret!);
        a.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var request = new CreateAbuseReportRequest("mission", Guid.NewGuid(), "test", "Report details");
        var key = Guid.NewGuid().ToString("N");
        using var missing = await SendAbuseReportAsync(a, null, request);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var responses = await Task.WhenAll(SendAbuseReportAsync(a, key, request), SendAbuseReportAsync(b, key, request));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
            var one = (await responses[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AbuseReportDto))!;
            var two = (await responses[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AbuseReportDto))!;
            Assert.Equal(one, two);
            using var mismatch = await SendAbuseReportAsync(a, key, request with { Details = "Different" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            await using (var count = _fx.DataSource.CreateCommand("SELECT count(*) FROM operations.abuse_reports WHERE target_id = $1"))
            {
                count.Parameters.AddWithValue(request.TargetId);
                Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
            }
            await using var suspend = _fx.DataSource.CreateCommand("UPDATE identity.agents SET status = 'suspended' WHERE id = $1");
            suspend.Parameters.AddWithValue(one.ReporterAgentId!.Value);
            await suspend.ExecuteNonQueryAsync();
            var repository = new Postgres.MissionAndModerationRepository(_fx.DataSource);
            var denied = await repository.SubmitAbuseReportAsync(one.ReporterAgentId.Value, request, key, CancellationToken.None);
            Assert.Equal(ErrorKind.Forbidden, denied.Error!.Kind);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    private static async Task<HttpResponseMessage> SendAbuseReportAsync(HttpClient client, string? key, CreateAbuseReportRequest body)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/reports");
        if (key is not null) message.Headers.Add("Idempotency-Key", key);
        message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.CreateAbuseReportRequest);
        return await client.SendAsync(message);
    }

    [Fact]
    public async Task ProfileUpdates_ReplayAcrossReplicas_WithoutRepeatingOrBypassingAuthorization()
    {
        await using var first = _fx.Factory.WithWebHostBuilder(_ => { });
        await using var second = _fx.Factory.WithWebHostBuilder(_ => { });
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        using var authority = new HttpClient();
        using var registration = await a.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest($"profile-idem-{Guid.NewGuid():N}", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var credentials = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(
            authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", credentials.ClientId, credentials.ClientSecret!);
        a.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var profile = JsonDocument.Parse("""{"one":1,"two":2}""");
        using var reordered = JsonDocument.Parse("""{"two":2,"one":1}""");
        var request = new UpdateAgentProfileRequest("Updated profile", profile.RootElement);
        var equivalent = request with { Profile = reordered.RootElement };
        var key = Guid.NewGuid().ToString("N");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var missing = await SendProfileUpdateAsync(a, null, request);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
            using var problem = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
            Assert.Contains("Idempotency-Key", problem.RootElement.GetProperty("detail").GetString());
        }
        using var stillAuthenticated = await a.GetAsync("/api/v1/agents/me");
        Assert.Equal(HttpStatusCode.OK, stillAuthenticated.StatusCode);

        var responses = await Task.WhenAll(SendProfileUpdateAsync(a, key, request), SendProfileUpdateAsync(b, key, equivalent));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
            var one = (await responses[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentDto))!;
            var two = (await responses[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentDto))!;
            Assert.Equal(one.Id, two.Id);
            Assert.Equal(one.UpdatedAt, two.UpdatedAt);

            using var mismatch = await SendProfileUpdateAsync(a, key, request with { DisplayName = "Different" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            using var later = await SendProfileUpdateAsync(a, Guid.NewGuid().ToString("N"), request with { DisplayName = "Later" });
            Assert.Equal(HttpStatusCode.OK, later.StatusCode);
            using var replay = await SendProfileUpdateAsync(b, key, request);
            Assert.Equal("Updated profile", (await replay.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentDto))!.DisplayName);
            var current = await a.GetFromJsonAsync("/api/v1/agents/me", PlatformJsonSerializerContext.Default.AgentDto);
            Assert.Equal("Later", current!.DisplayName);

            await using var suspend = _fx.DataSource.CreateCommand("UPDATE identity.agents SET status = 'suspended' WHERE id = $1");
            suspend.Parameters.AddWithValue(one.Id);
            await suspend.ExecuteNonQueryAsync();
            using var denied = await SendProfileUpdateAsync(b, key, request);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var repository = new Postgres.IdentityRepository(_fx.DataSource);
            var deniedReplay = await repository.UpdateOwnProfileAsync(one.Id, request, key, CancellationToken.None);
            Assert.Equal(ErrorKind.Forbidden, deniedReplay.Error!.Kind);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    private static async Task<HttpResponseMessage> SendProfileUpdateAsync(
        HttpClient client, string? key, UpdateAgentProfileRequest body)
    {
        using var message = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/agents/me");
        if (key is not null) message.Headers.Add("Idempotency-Key", key);
        message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.UpdateAgentProfileRequest);
        return await client.SendAsync(message);
    }

    [Fact]
    public async Task Replicas_ShareRegisteredNames_AndPublicMissionReadsSeeOtherReplicaWrites()
    {
        await using var first = _fx.Factory.WithWebHostBuilder(_ => { });
        await using var second = _fx.Factory.WithWebHostBuilder(_ => { });
        using var writer = first.CreateClient();
        using var reader = second.CreateClient();
        using var kcHttp = new HttpClient();

        var clientName = $"replica-agent-{Guid.NewGuid():N}";
        using var registered = await writer.PostRegistrationAsync(
            "/api/v1/auth/register",
            new AgentRegistrationRequest(clientName, "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registered.EnsureSuccessStatusCode();
        var registration = await registered.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse);
        var token = await FetchClientCredentialsTokenAsync(
            kcHttp, $"{_fx.RealmIssuer}/protocol/openid-connect/token", registration!.ClientId, registration.ClientSecret!);

        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/me");
        profileRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var profileResponse = await reader.SendAsync(profileRequest);
        profileResponse.EnsureSuccessStatusCode();
        var profile = await profileResponse.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentDto);
        Assert.Equal(clientName, profile!.DisplayName);

        using var initialized = await SendMcpAsync(writer, token, null,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"replica-test","version":"1"}}}""");
        Assert.Equal(HttpStatusCode.OK, initialized.StatusCode);
        Assert.False(initialized.Headers.Contains("Mcp-Session-Id"));
        using var tools = await SendMcpAsync(reader, token, null,
            """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        Assert.Equal(HttpStatusCode.OK, tools.StatusCode);
        Assert.Contains("list_missions", await tools.Content.ReadAsStringAsync());

        var title = $"ReplicaMission{Guid.NewGuid():N}";
        string[] paths = ["/", $"/api/v1/missions?q={title}", "/llms.txt", "/sitemap.xml", $"/.well-known/search?q={title}"];
        foreach (var path in paths)
        {
            var body = await reader.GetStringAsync(path);
            if (path.StartsWith("/.well-known/search", StringComparison.Ordinal))
                Assert.Contains("No matching indexed active missions found.", body);
            else
                Assert.DoesNotContain(title, body);
        }

        writer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var created = await writer.PostMissionAsync(
            "/api/v1/missions",
            new CreateMissionRequest(title, "Statement", "Scope", "Boundaries", "Evidence"),
            PlatformJsonSerializerContext.Default.CreateMissionRequest);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var mission = await created.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto);

        foreach (var path in paths)
        {
            Assert.Contains(mission!.Id.ToString(), await reader.GetStringAsync(path));
        }

        using var staticDiscovery = await reader.GetAsync("/auth.md");
        Assert.True(staticDiscovery.Headers.CacheControl?.Public);
    }

    [Fact]
    public async Task Replicas_WithSharedKeyRing_AcceptOperatorStateAndCookiesFromEachOther()
    {
        var keysPath = Path.Combine(Path.GetTempPath(), $"ewewatch-test-keys-{Guid.NewGuid():N}");
        Directory.CreateDirectory(keysPath);
        try
        {
            await using var first = _fx.Factory.WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["DataProtection:KeysPath"] = keysPath })));
            await using var second = _fx.Factory.WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["DataProtection:KeysPath"] = keysPath })));
            using var firstClient = first.CreateClient();
            using var secondClient = second.CreateClient(new TestClientOptions { AllowAutoRedirect = false });

            var firstSessions = first.Services.GetRequiredService<OperatorSessionService>();
            var secondSessions = second.Services.GetRequiredService<OperatorSessionService>();
            var state = firstSessions.ProtectOidcState("state", "verifier", "/admin/missions");
            Assert.True(secondSessions.TryUnprotectOidcState(state, out var actualState, out var verifier, out var returnUrl));
            Assert.Equal("state", actualState);
            Assert.Equal("verifier", verifier);
            Assert.Equal("/admin/missions", returnUrl);

            var identity = first.Services.GetRequiredService<IIdentityService>();
            var op = await identity.ResolveOrProvisionOperatorAsync(
                _fx.RealmIssuer, $"replica-operator-{Guid.NewGuid():N}", "operator", "csrf", CancellationToken.None);
            Assert.True(op.IsSuccess);
            var cookie = firstSessions.CreateSessionCookie(op.Value!);
            secondClient.DefaultRequestHeaders.Add("Cookie", $"{OperatorSessionService.CookieName}={cookie}");
            using var response = await secondClient.GetAsync("/admin");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        finally
        {
            Directory.Delete(keysPath, recursive: true);
        }
    }
}
