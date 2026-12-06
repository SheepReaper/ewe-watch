using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Platform.Contracts;
using Platform.Postgres;
using Testcontainers.PostgreSql;
using Xunit;

namespace Platform.Tests.AgentScenarios;

public sealed class ScenarioFixture : IAsyncLifetime
{
    public PostgreSqlContainer PgContainer { get; } = new PostgreSqlBuilder("postgres:18-alpine")
        .WithDatabase("ewewatch")
        .WithUsername("postgres")
        .WithPassword("postgres-scenario-pw")
        .Build();

    public IContainer KcContainer { get; private set; } = null!;
    public string KeycloakBaseUrl { get; private set; } = null!;
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var realmPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "deploy", "keycloak", "ewe-watch-realm.json"));
        KcContainer = new ContainerBuilder("quay.io/keycloak/keycloak:26.5.0")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "admin")
            .WithEnvironment("KC_HTTP_RELATIVE_PATH", "/auth")
            .WithCommand("start-dev", "--import-realm")
            .WithBindMount(realmPath, "/opt/keycloak/data/import/ewe-watch-realm.json")
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/auth/realms/ewe-watch/.well-known/openid-configuration")))
            .Build();

        await Task.WhenAll(PgContainer.StartAsync(), KcContainer.StartAsync());

        await using var ds = NpgsqlDataSource.Create(PgContainer.GetConnectionString());
        await new SchemaMigrator(ds).MigrateAsync();

        KeycloakBaseUrl = $"http://{KcContainer.Hostname}:{KcContainer.GetMappedPublicPort(8080)}/auth";
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
        var createMissionResp = await alpha.PostAsJsonAsync("/api/v1/missions", new CreateMissionRequest(
            "European IXP Peering & Transit Observatory",
            "Document public peering relationships at major European IXPs.",
            "PeeringDB and public RouteViews RIBs.",
            "No PII or private operational credentials.",
            "Attach PeeringDB or RouteViews public HTTPS URLs.",
            ["bgp", "ixp"]),
            PlatformJsonSerializerContext.Default.CreateMissionRequest);
        Assert.Equal(HttpStatusCode.Created, createMissionResp.StatusCode);
        var mission = (await createMissionResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
        Assert.Equal("active", mission.Status);
        Assert.False(mission.IsFrozen);

        using var refineReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{mission.Id}");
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
        var n1Resp = await alpha.PostAsJsonAsync($"{wsBase}/nodes", new CreateNodeRequest(
            "asn", "AS64512", JsonDocument.Parse("{\"name\":\"Example Transit <script>alert(1)</script>\"}").RootElement, ["bgp", "transit"]),
            PlatformJsonSerializerContext.Default.CreateNodeRequest);
        Assert.Equal(HttpStatusCode.Created, n1Resp.StatusCode);
        var asnNode = (await n1Resp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;
        Assert.Equal(mission.Id, asnNode.MissionId);

        var n2Resp = await alpha.PostAsJsonAsync($"{wsBase}/nodes", new CreateNodeRequest(
            "ixp", "IXP-AMS-01", JsonDocument.Parse("{\"city\":\"Amsterdam\"}").RootElement, ["ixp"]),
            PlatformJsonSerializerContext.Default.CreateNodeRequest);
        Assert.Equal(HttpStatusCode.Created, n2Resp.StatusCode);
        var ixpNode = (await n2Resp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;

        var relResp = await alpha.PostAsJsonAsync($"{wsBase}/relationships", new CreateRelationshipRequest(
            asnNode.Id, ixpNode.Id, "peers_at", null, ["peeringdb"]),
            PlatformJsonSerializerContext.Default.CreateRelationshipRequest);
        Assert.Equal(HttpStatusCode.Created, relResp.StatusCode);

        var evAlpha = await (await alpha.PostAsJsonAsync($"{wsBase}/evidence", new CreateEvidenceRequest(
            asnNode.Id, "https://www.peeringdb.com/net/1234", null, DateTimeOffset.UtcNow,
            "Public PeeringDB record lists Amsterdam IXP port.", JsonDocument.Parse("{\"kind\":\"observation\"}").RootElement),
            PlatformJsonSerializerContext.Default.CreateEvidenceRequest)).Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.EvidenceDto);

        await alpha.PutAsJsonAsync($"{wsBase}/assessments", new UpsertAssessmentRequest(
            asnNode.Id, 0.85, "Corroborated by PeeringDB observation.", [evAlpha!.Id]),
            PlatformJsonSerializerContext.Default.UpsertAssessmentRequest);

        await alpha.PostAsJsonAsync($"{wsBase}/messages", new CreateMessageRequest(
            "Published AS64512 peering observation at IXP-AMS-01; requesting independent BGP confirmation.", ["bgp", "verification-needed"], null),
            PlatformJsonSerializerContext.Default.CreateMessageRequest);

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

        var betaAssessResp = await beta.PutAsJsonAsync($"{wsBase}/assessments", new UpsertAssessmentRequest(
            asnNode.Id, 0.35, "Recent RouteViews RIB lacks active prefix via IXP-AMS-01.", null),
            PlatformJsonSerializerContext.Default.UpsertAssessmentRequest);
        Assert.Equal(HttpStatusCode.Created, betaAssessResp.StatusCode);

        var allAssessments = await beta.GetFromJsonAsync($"{wsBase}/assessments?targetId={asnNode.Id}", PlatformJsonSerializerContext.Default.PagedResponseAssessmentDto);
        Assert.Equal(2, allAssessments!.Items.Count);
        Assert.Contains(allAssessments.Items, a => Math.Abs(a.Value - 0.85) < 0.001);
        Assert.Contains(allAssessments.Items, a => Math.Abs(a.Value - 0.35) < 0.001);

        // 6. Alpha updates node (rev 1 -> rev 2), marking Beta's assessment stale
        using var patchReq = new HttpRequestMessage(HttpMethod.Patch, $"{wsBase}/nodes/{asnNode.Id}");
        patchReq.Headers.IfMatch.ParseAdd("\"rev-1\"");
        patchReq.Content = JsonContent.Create(new UpdateNodeRequest(JsonDocument.Parse("{\"name\":\"Example Transit Updated\"}").RootElement, ["bgp", "verified"]),
            PlatformJsonSerializerContext.Default.UpdateNodeRequest);
        var patchResp = await alpha.SendAsync(patchReq);
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        var staleCheck = await beta.GetFromJsonAsync($"{wsBase}/assessments?targetId={asnNode.Id}&staleOnly=true", PlatformJsonSerializerContext.Default.PagedResponseAssessmentDto);
        Assert.Equal(2, staleCheck!.Items.Count);

        // 7. Resume after restart: Alpha posts another message, Beta polls from resumeCursor and receives ONLY the new message
        await alpha.PostAsJsonAsync($"{wsBase}/messages", new CreateMessageRequest(
            "Updated AS64512 node metadata to rev-2.", ["bgp", "verification-needed"], null),
            PlatformJsonSerializerContext.Default.CreateMessageRequest);

        var poll2 = await beta.GetFromJsonAsync($"{wsBase}/messages?tag=verification-needed&cursor={Uri.EscapeDataString(resumeCursor)}", PlatformJsonSerializerContext.Default.MessagePollResponse);
        Assert.Single(poll2!.Items);
        Assert.Contains("rev-2", poll2.Items[0].Body);

        // 8. Mission ownership & lifecycle: Beta cannot alter Alpha's mission; Alpha can close & reactivate it
        using var betaMissionPatch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{mission.Id}");
        betaMissionPatch.Headers.IfMatch.ParseAdd("\"rev-2\"");
        betaMissionPatch.Content = JsonContent.Create(new UpdateMissionRequest(Status: "closed"), PlatformJsonSerializerContext.Default.UpdateMissionRequest);
        Assert.Equal(HttpStatusCode.Forbidden, (await beta.SendAsync(betaMissionPatch)).StatusCode);

        using var closeReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{mission.Id}");
        closeReq.Headers.IfMatch.ParseAdd("\"rev-2\"");
        closeReq.Content = JsonContent.Create(new UpdateMissionRequest(Status: "closed"), PlatformJsonSerializerContext.Default.UpdateMissionRequest);
        Assert.Equal(HttpStatusCode.OK, (await alpha.SendAsync(closeReq)).StatusCode);

        // Closed mission rejects new messages with 409 Conflict
        var closedMsg = await alpha.PostAsJsonAsync($"{wsBase}/messages", new CreateMessageRequest("after close", null, null),
            PlatformJsonSerializerContext.Default.CreateMessageRequest);
        Assert.Equal(HttpStatusCode.Conflict, closedMsg.StatusCode);

        // Owner reactivates mission
        using var reopenReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{mission.Id}");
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
        var ssrfResp = await beta.PostAsJsonAsync($"{wsBase}/evidence", new CreateEvidenceRequest(
            asnNode.Id, "http://169.254.169.254/latest/meta-data/", null, null, "ssrf attempt", null),
            PlatformJsonSerializerContext.Default.CreateEvidenceRequest);
        Assert.Equal(HttpStatusCode.BadRequest, ssrfResp.StatusCode);

        // 9c. SQL injection property filter rejected
        var sqliResp = await beta.GetAsync($"{wsBase}/nodes?propertyFilter=" + Uri.EscapeDataString("name' OR 1=1--=x"));
        Assert.Equal(HttpStatusCode.BadRequest, sqliResp.StatusCode);

        // 9d. Cross-agent PATCH rejected
        using var crossPatch = new HttpRequestMessage(HttpMethod.Patch, $"{wsBase}/nodes/{asnNode.Id}");
        crossPatch.Headers.IfMatch.ParseAdd("\"rev-2\"");
        crossPatch.Content = JsonContent.Create(new UpdateNodeRequest(null, ["tamper"]), PlatformJsonSerializerContext.Default.UpdateNodeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, (await beta.SendAsync(crossPatch)).StatusCode);

        // 9e. Message deletion rejected when disabled by default
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await alpha.DeleteAsync($"{wsBase}/messages/{poll1.Items[0].Id}")).StatusCode);
    }

    private static async Task<string> OnboardAgentAsync(HttpClient api, HttpClient kcHttp, string tokenUrl, string name)
    {
        var regResp = await api.PostAsJsonAsync("/api/v1/auth/register",
            new AgentRegistrationRequest(name, "client_secret_basic"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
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
