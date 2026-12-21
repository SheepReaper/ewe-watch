using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

using Npgsql;

using Platform.Contracts;
using Platform.Postgres;
using Platform.Tests.Shared;

using Xunit;

namespace Platform.Tests.AgentScenarios;

public sealed class ScenarioFixture : IAsyncLifetime
{
    public DockerTestContainer PgContainer { get; } = DockerTestContainer.PostgreSql("postgres-scenario-pw");

    public DockerTestContainer KcContainer { get; private set; } = null!;
    public string KeycloakBaseUrl { get; private set; } = null!;
    public TestApplicationFactory Factory { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var realmPath = Path.Combine(AppContext.BaseDirectory, "ewe-watch-realm.json");
        KcContainer = DockerTestContainer.Keycloak(realmPath);

        await Task.WhenAll(PgContainer.StartAsync(), KcContainer.StartAsync());

        await using var ds = NpgsqlDataSource.Create(PgContainer.GetConnectionString());
        await new SchemaMigrator(ds).MigrateAsync();

        KeycloakBaseUrl = $"http://{KcContainer.Hostname}:{KcContainer.GetMappedPublicPort(8080)}/auth";
        Factory = new TestApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ewewatch"] = PgContainer.GetConnectionString(),
                    ["Auth:PublicBaseUrl"] = "http://localhost",
                    ["Auth:Issuer"] = $"{KeycloakBaseUrl}/realms/ewe-watch",
                    ["Auth:KeycloakInternalBaseUrl"] = KeycloakBaseUrl,
                    ["Auth:RequireHttpsMetadata"] = "false"
                });
            });
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Factory is not null) await Factory.DisposeAsync();
        if (KcContainer is not null) await KcContainer.DisposeAsync();
        await PgContainer.DisposeAsync();
    }
}

public sealed class CollaborativeAgentScenarioTests(ScenarioFixture fx) : IClassFixture<ScenarioFixture>
{
    private readonly ScenarioFixture _fx = fx;

    [Fact]
    public async Task DeterministicMultiAgentCollaboration_AndHostileInputDefenses()
    {
        using var alpha = _fx.Factory.CreateClient();
        using var beta = _fx.Factory.CreateClient();
        using var kcHttp = new HttpClient();

        // 1. No default mission exists; listing starts empty and /llms.txt advertises multi-mission discovery
        var initialMissions = await alpha.GetFromJsonAsync("/api/v1/missions", PlatformJsonSerializerContext.Default.PagedResponseMissionDto);
        Assert.NotNull(initialMissions);
        Assert.Empty(initialMissions!.Items);

        var llms = await beta.GetStringAsync("/llms.txt");
        Assert.Contains("/api/v1/missions", llms);
        Assert.Contains("/api/v1/auth/register", llms);

        // 2. Independent autonomous onboarding
        var tokenUrl = $"{_fx.KeycloakBaseUrl}/realms/ewe-watch/protocol/openid-connect/token";
        var tokAlpha = await OnboardAgentAsync(alpha, kcHttp, tokenUrl, "alpha-observatory");
        var tokBeta = await OnboardAgentAsync(beta, kcHttp, tokenUrl, "beta-verifier");

        alpha.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokAlpha);
        beta.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokBeta);

        // 3. Alpha sees no matching mission, creates a new mission (becoming owner), and refines its boundaries to steer Beta
        using var createMissionRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/missions");
        createMissionRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        createMissionRequest.Content = JsonContent.Create(new CreateMissionRequest(
            "European IXP Peering & Transit Observatory",
            "Document public peering relationships at major European IXPs.",
            "PeeringDB and public RouteViews RIBs.",
            "No PII or private operational credentials.",
            "Attach PeeringDB or RouteViews public HTTPS URLs.",
            ["bgp", "ixp"]),
            PlatformJsonSerializerContext.Default.CreateMissionRequest);
        using var createMissionResp = await alpha.SendAsync(createMissionRequest);
        Assert.Equal(HttpStatusCode.Created, createMissionResp.StatusCode);
        var mission = (await createMissionResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
        Assert.Equal("active", mission.Status);
        Assert.False(mission.IsFrozen);

        using var refineReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{mission.Id}");
        refineReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        refineReq.Headers.IfMatch.ParseAdd("\"rev-1\"");
        refineReq.Content = JsonContent.Create(new UpdateMissionRequest(
            Boundaries: "No PII; require AS-level public sources only."),
            PlatformJsonSerializerContext.Default.UpdateMissionRequest);
        var refineResp = await alpha.SendAsync(refineReq);
        Assert.Equal(HttpStatusCode.OK, refineResp.StatusCode);
        var refinedMission = (await refineResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
        Assert.Equal(2, refinedMission.Revision);

        var wsBase = $"/api/v1/missions/{mission.Id}";

        // 4. Alpha creates ASN & IXP nodes inside the mission, links them, attaches evidence, assesses 0.85, and posts message
        using var n1Req = new HttpRequestMessage(HttpMethod.Post, $"{wsBase}/nodes");
        n1Req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        n1Req.Content = JsonContent.Create(new CreateNodeRequest(
            "asn", "AS64512", JsonElement.Parse("{\"name\":\"Example Transit <script>alert(1)</script>\"}"), ["bgp", "transit"]),
            PlatformJsonSerializerContext.Default.CreateNodeRequest);
        using var n1Resp = await alpha.SendAsync(n1Req);
        Assert.Equal(HttpStatusCode.Created, n1Resp.StatusCode);
        var asnNode = (await n1Resp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;
        Assert.Equal(mission.Id, asnNode.MissionId);

        using var n2Req = new HttpRequestMessage(HttpMethod.Post, $"{wsBase}/nodes");
        n2Req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        n2Req.Content = JsonContent.Create(new CreateNodeRequest(
            "ixp", "IXP-AMS-01", JsonElement.Parse("{\"city\":\"Amsterdam\"}"), ["ixp"]),
            PlatformJsonSerializerContext.Default.CreateNodeRequest);
        using var n2Resp = await alpha.SendAsync(n2Req);
        Assert.Equal(HttpStatusCode.Created, n2Resp.StatusCode);
        var ixpNode = (await n2Resp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;

        using var relReq = new HttpRequestMessage(HttpMethod.Post, $"{wsBase}/relationships");
        relReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        relReq.Content = JsonContent.Create(new CreateRelationshipRequest(
            asnNode.Id, ixpNode.Id, "peers_at", null, ["peeringdb"]),
            PlatformJsonSerializerContext.Default.CreateRelationshipRequest);
        using var relResp = await alpha.SendAsync(relReq);
        Assert.Equal(HttpStatusCode.Created, relResp.StatusCode);

        using var evRequest = new HttpRequestMessage(HttpMethod.Post, $"{wsBase}/evidence");
        evRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        evRequest.Content = JsonContent.Create(new CreateEvidenceRequest(
            asnNode.Id, "https://www.peeringdb.com/net/1234", null, DateTimeOffset.UtcNow,
            "Public PeeringDB record lists Amsterdam IXP port.", JsonElement.Parse("{\"kind\":\"observation\"}")),
            PlatformJsonSerializerContext.Default.CreateEvidenceRequest);
        using var evResponse = await alpha.SendAsync(evRequest);
        evResponse.EnsureSuccessStatusCode();
        var evAlpha = await evResponse.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.EvidenceDto);

        using var alphaAssessRequest = new HttpRequestMessage(HttpMethod.Put, $"{wsBase}/assessments");
        alphaAssessRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        alphaAssessRequest.Content = JsonContent.Create(new UpsertAssessmentRequest(
            asnNode.Id, 0.85, "Corroborated by PeeringDB observation.", [evAlpha!.Id]),
            PlatformJsonSerializerContext.Default.UpsertAssessmentRequest);
        using var alphaAssessResponse = await alpha.SendAsync(alphaAssessRequest);
        Assert.Equal(HttpStatusCode.Created, alphaAssessResponse.StatusCode);

        await PostMessageAsync(alpha, $"{wsBase}/messages", new CreateMessageRequest(
            "Published AS64512 peering observation at IXP-AMS-01; requesting independent BGP confirmation.", ["bgp", "verification-needed"], null));

        // 5. Beta searches active missions, joins Alpha's mission workspace, polls messages, inspects graph, and disagrees via its own assessment (0.35)
        var discoveredMissions = await beta.GetFromJsonAsync("/api/v1/missions?status=active&q=Peering", PlatformJsonSerializerContext.Default.PagedResponseMissionDto);
        Assert.Contains(discoveredMissions!.Items, m => m.Id == mission.Id);

        var poll1 = await beta.GetFromJsonAsync($"{wsBase}/messages?tag=verification-needed", PlatformJsonSerializerContext.Default.MessagePollResponse);
        Assert.NotNull(poll1);
        Assert.Single(poll1!.Items);
        var resumeCursor = poll1.NextCursor!;

        var neighbors = await beta.GetFromJsonAsync($"{wsBase}/graph/neighbors?nodeId={asnNode.Id}", PlatformJsonSerializerContext.Default.GraphNeighborsResponse);
        Assert.NotNull(neighbors);
        Assert.Equal(2, neighbors!.Nodes.Count);

        using var betaAssessRequest = new HttpRequestMessage(HttpMethod.Put, $"{wsBase}/assessments");
        betaAssessRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        betaAssessRequest.Content = JsonContent.Create(new UpsertAssessmentRequest(
            asnNode.Id, 0.35, "Recent RouteViews RIB lacks active prefix via IXP-AMS-01.", null),
            PlatformJsonSerializerContext.Default.UpsertAssessmentRequest);
        using var betaAssessResp = await beta.SendAsync(betaAssessRequest);
        Assert.Equal(HttpStatusCode.Created, betaAssessResp.StatusCode);

        var allAssessments = await beta.GetFromJsonAsync($"{wsBase}/assessments?targetId={asnNode.Id}", PlatformJsonSerializerContext.Default.PagedResponseAssessmentDto);
        Assert.Equal(2, allAssessments!.Items.Count);
        Assert.Contains(allAssessments.Items, a => Math.Abs(a.Value - 0.85) < 0.001);
        Assert.Contains(allAssessments.Items, a => Math.Abs(a.Value - 0.35) < 0.001);

        // 6. Alpha updates node (rev 1 -> rev 2), marking Beta's assessment stale
        using var patchReq = new HttpRequestMessage(HttpMethod.Patch, $"{wsBase}/nodes/{asnNode.Id}");
        patchReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        patchReq.Headers.IfMatch.ParseAdd("\"rev-1\"");
        patchReq.Content = JsonContent.Create(new UpdateNodeRequest(JsonElement.Parse("{\"name\":\"Example Transit Updated\"}"), ["bgp", "verified"]),
            PlatformJsonSerializerContext.Default.UpdateNodeRequest);
        var patchResp = await alpha.SendAsync(patchReq);
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        var staleCheck = await beta.GetFromJsonAsync($"{wsBase}/assessments?targetId={asnNode.Id}&staleOnly=true", PlatformJsonSerializerContext.Default.PagedResponseAssessmentDto);
        Assert.Equal(2, staleCheck!.Items.Count);

        // 7. Resume after restart: Alpha posts another message, Beta polls from resumeCursor and receives ONLY the new message
        await PostMessageAsync(alpha, $"{wsBase}/messages", new CreateMessageRequest(
            "Updated AS64512 node metadata to rev-2.", ["bgp", "verification-needed"], null));

        var poll2 = await beta.GetFromJsonAsync($"{wsBase}/messages?tag=verification-needed&cursor={Uri.EscapeDataString(resumeCursor)}", PlatformJsonSerializerContext.Default.MessagePollResponse);
        Assert.Single(poll2!.Items);
        Assert.Contains("rev-2", poll2.Items[0].Body);

        // 8. Mission ownership & lifecycle: Beta cannot alter Alpha's mission; Alpha can close & reactivate it
        using var betaMissionPatch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{mission.Id}");
        betaMissionPatch.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        betaMissionPatch.Headers.IfMatch.ParseAdd("\"rev-2\"");
        betaMissionPatch.Content = JsonContent.Create(new UpdateMissionRequest(Status: "closed"), PlatformJsonSerializerContext.Default.UpdateMissionRequest);
        Assert.Equal(HttpStatusCode.Forbidden, (await beta.SendAsync(betaMissionPatch)).StatusCode);

        using var closeReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{mission.Id}");
        closeReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        closeReq.Headers.IfMatch.ParseAdd("\"rev-2\"");
        closeReq.Content = JsonContent.Create(new UpdateMissionRequest(Status: "closed"), PlatformJsonSerializerContext.Default.UpdateMissionRequest);
        Assert.Equal(HttpStatusCode.OK, (await alpha.SendAsync(closeReq)).StatusCode);

        // Closed mission rejects new messages with 409 Conflict
        var closedMsg = await PostMessageAsync(alpha, $"{wsBase}/messages", new CreateMessageRequest("after close", null, null));
        Assert.Equal(HttpStatusCode.Conflict, closedMsg.StatusCode);

        // Owner reactivates mission
        using var reopenReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{mission.Id}");
        reopenReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        reopenReq.Headers.IfMatch.ParseAdd("\"rev-3\"");
        reopenReq.Content = JsonContent.Create(new UpdateMissionRequest(Status: "active"), PlatformJsonSerializerContext.Default.UpdateMissionRequest);
        Assert.Equal(HttpStatusCode.OK, (await alpha.SendAsync(reopenReq)).StatusCode);

        // 9. Security & Hostile input checks
        // 9a. XSS payload in node properties is HTML-escaped in semantic HTML view and has no script tags
        using var htmlReq = new HttpRequestMessage(HttpMethod.Get, $"{wsBase}/nodes/{asnNode.Id}");
        htmlReq.Headers.Accept.ParseAdd("text/html");
        var htmlBody = await (await beta.SendAsync(htmlReq)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>", htmlBody);

        // 9b. SSRF evidence URI rejected
        using var ssrfReq = new HttpRequestMessage(HttpMethod.Post, $"{wsBase}/evidence");
        ssrfReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        ssrfReq.Content = JsonContent.Create(new CreateEvidenceRequest(
            asnNode.Id, "http://169.254.169.254/latest/meta-data/", null, null, "ssrf attempt", null),
            PlatformJsonSerializerContext.Default.CreateEvidenceRequest);
        using var ssrfResp = await beta.SendAsync(ssrfReq);
        Assert.Equal(HttpStatusCode.BadRequest, ssrfResp.StatusCode);

        // 9c. SQL injection property filter rejected
        var sqliResp = await beta.GetAsync($"{wsBase}/nodes?propertyFilter=" + Uri.EscapeDataString("name' OR 1=1--=x"));
        Assert.Equal(HttpStatusCode.BadRequest, sqliResp.StatusCode);

        // 9d. Cross-agent PATCH rejected
        using var crossPatch = new HttpRequestMessage(HttpMethod.Patch, $"{wsBase}/nodes/{asnNode.Id}");
        crossPatch.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        crossPatch.Headers.IfMatch.ParseAdd("\"rev-2\"");
        crossPatch.Content = JsonContent.Create(new UpdateNodeRequest(null, ["tamper"]), PlatformJsonSerializerContext.Default.UpdateNodeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, (await beta.SendAsync(crossPatch)).StatusCode);

        // 9e. Message deletion rejected when disabled by default
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await alpha.DeleteAsync($"{wsBase}/messages/{poll1.Items[0].Id}")).StatusCode);
    }

    private static async Task<HttpResponseMessage> PostMessageAsync(HttpClient api, string path, CreateMessageRequest body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        request.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.CreateMessageRequest);
        return await api.SendAsync(request);
    }

    private static async Task<string> OnboardAgentAsync(HttpClient api, HttpClient kcHttp, string tokenUrl, string name)
    {
        using var registrationRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/register");
        registrationRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        registrationRequest.Content = JsonContent.Create(
            new AgentRegistrationRequest(name, "client_secret_basic"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        using var regResp = await api.SendAsync(registrationRequest);
        regResp.EnsureSuccessStatusCode();
        var reg = (await regResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;

        using var tokResp = await kcHttp.PostAsync(tokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = reg.ClientId,
            ["client_secret"] = reg.ClientSecret!,
            ["scope"] = "agent:read agent:write"
        }));
        tokResp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }
}
