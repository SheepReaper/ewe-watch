using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Platform.Contracts;
using Platform.Postgres;
using Testcontainers.PostgreSql;
using Xunit;

namespace Platform.Tests.Integration;

public sealed class KeycloakPlatformFixture : IAsyncLifetime
{
    public PostgreSqlContainer PgContainer { get; } = new PostgreSqlBuilder("postgres:18-alpine")
        .WithDatabase("ewewatch")
        .WithUsername("postgres")
        .WithPassword("postgres-test-pw")
        .Build();

    public IContainer KcContainer { get; private set; } = null!;
    public string KeycloakBaseUrl { get; private set; } = null!;
    public string RealmIssuer => $"{KeycloakBaseUrl}/realms/ewe-watch";
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var realmPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "deploy", "keycloak", "ewe-watch-realm.json"));
        Assert.True(File.Exists(realmPath), $"Realm JSON not found at {realmPath}");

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

        DataSource = NpgsqlDataSource.Create(PgContainer.GetConnectionString());
        var migrator = new SchemaMigrator(DataSource);
        await migrator.MigrateAsync();

        var kcPort = KcContainer.GetMappedPublicPort(8080);
        KeycloakBaseUrl = $"http://{KcContainer.Hostname}:{kcPort}/auth";

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ewewatch"] = PgContainer.GetConnectionString(),
                    ["Auth:PublicBaseUrl"] = "http://localhost",
                    ["Auth:Issuer"] = RealmIssuer,
                    ["Auth:KeycloakInternalBaseUrl"] = KeycloakBaseUrl,
                    ["Auth:RequireHttpsMetadata"] = "false",
                    ["Auth:EnableDPoP"] = "true"
                });
            });
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Factory is not null) await Factory.DisposeAsync();
        if (DataSource is not null) await DataSource.DisposeAsync();
        if (KcContainer is not null) await KcContainer.DisposeAsync();
        await PgContainer.DisposeAsync();
    }
}

public sealed partial class KeycloakAuthAndMcpIntegrationTests(KeycloakPlatformFixture fx) : IClassFixture<KeycloakPlatformFixture>
{
    private readonly KeycloakPlatformFixture _fx = fx;

    [Fact]
    public async Task DiscoveryEndpointsAndOpenApi_ReflectEnabledCapabilities()
    {
        using var client = _fx.Factory.CreateClient();

        var llms = await client.GetStringAsync("/llms.txt");
        Assert.Contains("EweWatch", llms);
        Assert.Contains("Message Deletion Enabled: false", llms);

        var prm = await client.GetFromJsonAsync("/.well-known/oauth-protected-resource", PlatformJsonSerializerContext.Default.OAuthProtectedResourceMetadata);
        Assert.NotNull(prm);
        Assert.Contains("agent:read", prm!.ScopesSupported);
        Assert.Contains("dpop", prm.BearerMethodsSupported);

        // Path-inserted RFC 8414 metadata matches configured issuer path and rejects bogus paths
        var issuerPath = new Uri(_fx.RealmIssuer).AbsolutePath.Trim('/');
        var pathInsertedAs = await client.GetFromJsonAsync(
            $"/.well-known/oauth-authorization-server/{issuerPath}",
            PlatformJsonSerializerContext.Default.OAuthAuthorizationServerMetadata);
        Assert.NotNull(pathInsertedAs);
        Assert.EndsWith("/api/v1/auth/register", pathInsertedAs!.RegistrationEndpoint, StringComparison.Ordinal);
        var rawAsJson = await client.GetStringAsync("/.well-known/oauth-authorization-server");
        Assert.DoesNotContain("\"agent_auth\"", rawAsJson, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/.well-known/oauth-authorization-server/realms/wrong")).StatusCode);

        // /auth.md returns markdown auth discovery guide + public static Cache-Control
        using var authMdResp = await client.GetAsync("/auth.md");
        Assert.Equal(HttpStatusCode.OK, authMdResp.StatusCode);
        Assert.Equal("text/markdown", authMdResp.Content.Headers.ContentType?.MediaType);
        Assert.True(authMdResp.Headers.CacheControl?.Public);
        Assert.Equal(TimeSpan.FromSeconds(300), authMdResp.Headers.CacheControl?.MaxAge);
        var authMd = await authMdResp.Content.ReadAsStringAsync();
        Assert.Contains("# EweWatch auth.md", authMd);
        Assert.Contains("RFC 7591", authMd);
        Assert.DoesNotContain("Identity type: `anonymous`", authMd, StringComparison.Ordinal);
        Assert.DoesNotContain("/.well-known/oauth-protected-resource`", authMd, StringComparison.Ordinal);
        Assert.Contains("/api/v1/auth/register", authMd);

        // RFC 9727 API catalog, SEP-1649 MCP server card, Agent Skills v0.2.0, ARD ai-catalog, robots.txt, and sitemap.xml
        var apiCatalogResp = await client.GetAsync("/.well-known/api-catalog");
        Assert.Equal(HttpStatusCode.OK, apiCatalogResp.StatusCode);
        Assert.Equal("application/linkset+json", apiCatalogResp.Content.Headers.ContentType?.MediaType);
        var catalog = await apiCatalogResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.ApiCatalogDocument);
        Assert.NotNull(catalog);
        Assert.Contains(catalog!.Linkset, e => e.Anchor.EndsWith("/api/v1", StringComparison.Ordinal));
        Assert.Contains(catalog.Linkset, e => e.Anchor.EndsWith("/mcp", StringComparison.Ordinal));

        using var serverCardResp = await client.GetAsync("/.well-known/mcp/server-card.json");
        Assert.Equal(HttpStatusCode.OK, serverCardResp.StatusCode);
        Assert.True(serverCardResp.Headers.CacheControl?.Public);
        var serverCard = await serverCardResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.McpServerCard);
        Assert.NotNull(serverCard);
        Assert.Equal("ewe-watch", serverCard!.ServerInfo.Name);
        var buildMetadata = typeof(KeycloakAuthAndMcpIntegrationTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value);
        Assert.Equal(buildMetadata["BuildVersion"], serverCard.ServerInfo.Version);
        Assert.Equal(serverCard.ServerInfo.Version, serverCard.Version);
        Assert.Equal(buildMetadata["SourceRevisionId"], serverCard.Revision);
        Assert.Equal("ewe-watch", serverCard.Name);
        Assert.EndsWith("/mcp", serverCard.Transport.Endpoint, StringComparison.Ordinal);
        Assert.NotNull(serverCard.Capabilities.Tools);

        var skillsIndex = await client.GetFromJsonAsync(
            "/.well-known/agent-skills/index.json",
            PlatformJsonSerializerContext.Default.AgentSkillsIndex);
        Assert.NotNull(skillsIndex);
        Assert.Equal("https://schemas.agentskills.io/discovery/0.2.0/schema.json", skillsIndex!.Schema);
        var skillEntry = Assert.Single(skillsIndex.Skills);
        var skillMdText = await client.GetStringAsync("/.well-known/agent-skills/ewe-watch/SKILL.md");
        var expectedSkillDigest = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(skillMdText)))}";
        Assert.Equal(expectedSkillDigest, skillEntry.Digest);

        using var ardResp = await client.GetAsync("/.well-known/ai-catalog.json");
        Assert.Equal(HttpStatusCode.OK, ardResp.StatusCode);
        Assert.Equal("*", ardResp.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var ard = await ardResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.ArdCatalogDocument);
        Assert.NotNull(ard);
        Assert.Equal("1.0", ard!.SpecVersion);
        Assert.Contains(ard.Entries, e => e.Type == "application/mcp-server-card+json");

        var robots = await client.GetStringAsync("/robots.txt");
        Assert.Contains("Disallow: /admin", robots);
        Assert.Contains("Sitemap:", robots);
        Assert.Contains("/sitemap.xml", robots);
        Assert.Contains("Agentmap:", robots);

        var sitemap = await client.GetStringAsync("/sitemap.xml");
        Assert.Contains("<urlset", sitemap);
        Assert.Contains("/llms.txt", sitemap);
        Assert.Contains("/api/v1/missions", sitemap);

        // Public HTML landing page includes discovery headers, SEO/JSON-LD/Search/ARD tags, no public edge caching, and omits auth-gated /api/v1/agents nav link
        using var landingHtmlReq = new HttpRequestMessage(HttpMethod.Get, "/");
        landingHtmlReq.Headers.Accept.ParseAdd("text/html");
        using var landingHtmlResp = await client.SendAsync(landingHtmlReq);
        Assert.Equal(HttpStatusCode.OK, landingHtmlResp.StatusCode);
        Assert.Equal("text/html", landingHtmlResp.Content.Headers.ContentType?.MediaType);
        Assert.False(landingHtmlResp.Headers.CacheControl?.Public ?? false);
        Assert.Contains("Accept", landingHtmlResp.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        Assert.True(landingHtmlResp.Headers.TryGetValues("Link", out var linkValues));
        var joinedLinks = string.Join("\n", linkValues!);
        Assert.Contains("rel=\"service-desc\"", joinedLinks);
        Assert.Contains("rel=\"api-catalog\"", joinedLinks);
        Assert.Contains("rel=\"ai-catalog\"", joinedLinks);
        var landingHtml = await landingHtmlResp.Content.ReadAsStringAsync();
        Assert.Contains("<meta name=\"description\"", landingHtml);
        Assert.Contains("<link rel=\"canonical\"", landingHtml);
        Assert.Contains("<link rel=\"ai-catalog\"", landingHtml);
        Assert.Contains("<meta name=\"agent:endpoint\"", landingHtml);
        Assert.Contains("application/ld+json", landingHtml);
        Assert.DoesNotContain("href=\"/api/v1/agents\"", landingHtml);

        // Markdown and JSON content negotiation on / stay isolated despite output caching
        using var landingMdReq = new HttpRequestMessage(HttpMethod.Get, "/");
        landingMdReq.Headers.Accept.ParseAdd("text/markdown");
        using var landingMdResp = await client.SendAsync(landingMdReq);
        Assert.Equal(HttpStatusCode.OK, landingMdResp.StatusCode);
        Assert.Equal("text/markdown", landingMdResp.Content.Headers.ContentType?.MediaType);
        Assert.False(landingMdResp.Headers.CacheControl?.Public ?? false);
        Assert.True(landingMdResp.Headers.TryGetValues("x-markdown-tokens", out _));
        Assert.Contains("Accept", landingMdResp.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        var landingMd = await landingMdResp.Content.ReadAsStringAsync();
        Assert.Contains("/.well-known/search?q={query}", landingMd);
        Assert.Contains("# EweWatch Platform", landingMd);

        using var landingJsonReq = new HttpRequestMessage(HttpMethod.Get, "/");
        landingJsonReq.Headers.Accept.ParseAdd("application/json");
        using var landingJsonResp = await client.SendAsync(landingJsonReq);
        Assert.Equal(HttpStatusCode.OK, landingJsonResp.StatusCode);
        Assert.Equal("application/json", landingJsonResp.Content.Headers.ContentType?.MediaType);
        Assert.False(landingJsonResp.Headers.CacheControl?.Public ?? false);

        var openApi = await client.GetStringAsync("/openapi/v1.json");
        Assert.Contains("/api/v1/missions", openApi);
        Assert.Contains("/api/v1/missions/{missionId}/nodes", openApi);
        Assert.DoesNotContain("DeleteMessage", openApi);

        using (var openApiDoc = JsonDocument.Parse(openApi))
        {
            var paths = openApiDoc.RootElement.GetProperty("paths")
                .EnumerateObject()
                .Select(p => p.Name)
                .ToArray();

            Assert.NotEmpty(paths);
            Assert.All(paths, p => Assert.StartsWith("/api/v1/", p, StringComparison.Ordinal));

            string[] excludedPaths =
            [
                "/",
                "/favicon.ico",
                "/llms.txt",
                "/health/live",
                "/health/ready",
                "/.well-known/oauth-protected-resource",
                "/.well-known/oauth-authorization-server",
                "/mcp"
            ];
            foreach (var excluded in excludedPaths)
            {
                Assert.DoesNotContain(excluded, paths);
            }

            Assert.DoesNotContain(paths, p => p.StartsWith("/admin", StringComparison.Ordinal));
            Assert.DoesNotContain(paths, p => p.StartsWith("/openapi", StringComparison.Ordinal));
            Assert.DoesNotContain(paths, p => p.StartsWith("/scalar", StringComparison.Ordinal));

            string[] expectedPublicPaths =
            [
                "/api/v1/auth/register",
                "/api/v1/missions",
                "/api/v1/missions/{missionId}",
                "/api/v1/agents/me",
                "/api/v1/reports",
                "/api/v1/missions/{missionId}/nodes",
                "/api/v1/missions/{missionId}/messages"
            ];
            foreach (var expected in expectedPublicPaths)
            {
                Assert.Contains(expected, paths);
            }

            // Document-level OpenAPI features for Scalar UI
            var root = openApiDoc.RootElement;
            var info = root.GetProperty("info");
            Assert.Equal("EweWatch API", info.GetProperty("title").GetString());
            Assert.False(string.IsNullOrWhiteSpace(info.GetProperty("summary").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(info.GetProperty("description").GetString()));
            Assert.True(info.TryGetProperty("contact", out var contact) && !string.IsNullOrWhiteSpace(contact.GetProperty("url").GetString()));

            var servers = root.GetProperty("servers");
            Assert.True(servers.GetArrayLength() > 0);
            Assert.True(root.TryGetProperty("externalDocs", out var extDocs) &&
                        extDocs.GetProperty("url").GetString()!.EndsWith("/llms.txt", StringComparison.Ordinal));

            var securitySchemes = root.GetProperty("components").GetProperty("securitySchemes");
            Assert.True(securitySchemes.TryGetProperty("Bearer", out _));
            Assert.True(securitySchemes.TryGetProperty("OAuth2", out var oauth2));
            var ccScopes = oauth2.GetProperty("flows").GetProperty("clientCredentials").GetProperty("scopes");
            Assert.True(ccScopes.TryGetProperty("agent:read", out _));
            Assert.True(ccScopes.TryGetProperty("agent:write", out _));

            var expectedTags = new HashSet<string>(
                ["Authentication", "Missions", "Agents", "Moderation", "Nodes", "Relationships", "Graph", "Evidence", "Assessments", "Messages"],
                StringComparer.Ordinal);
            var docTags = root.GetProperty("tags").EnumerateArray().ToArray();
            Assert.Equal(expectedTags.Count, docTags.Length);
            foreach (var t in docTags)
            {
                Assert.Contains(t.GetProperty("name").GetString()!, expectedTags);
                Assert.False(string.IsNullOrWhiteSpace(t.GetProperty("description").GetString()));
            }
            Assert.True(root.TryGetProperty("x-tagGroups", out var tagGroups) && tagGroups.GetArrayLength() == 2);

            // Operation-level invariants across all endpoints
            HashSet<string> anonymousOps = ["RegisterAgent", "ListMissions", "GetMission"];
            foreach (var pathProp in root.GetProperty("paths").EnumerateObject())
            {
                foreach (var methodProp in pathProp.Value.EnumerateObject())
                {
                    if (methodProp.Name is "parameters" or "servers" or "summary" or "description") continue;
                    var op = methodProp.Value;
                    var opId = op.GetProperty("operationId").GetString();
                    var summary = op.GetProperty("summary").GetString();
                    var description = op.GetProperty("description").GetString();
                    Assert.False(string.IsNullOrWhiteSpace(opId));
                    Assert.False(string.IsNullOrWhiteSpace(summary));
                    Assert.False(summary!.StartsWith("/", StringComparison.Ordinal));
                    Assert.False(string.IsNullOrWhiteSpace(description));

                    var opTags = op.GetProperty("tags").EnumerateArray().Select(e => e.GetString()!).ToArray();
                    Assert.Single(opTags);
                    Assert.Contains(opTags[0], expectedTags);

                    var responses = op.GetProperty("responses");
                    Assert.Contains(responses.EnumerateObject(), r => r.Name.StartsWith("2", StringComparison.Ordinal));

                    if (anonymousOps.Contains(opId!))
                    {
                        Assert.False(op.TryGetProperty("security", out _), $"Expected {opId} to allow anonymous access.");
                    }
                    else
                    {
                        Assert.True(op.TryGetProperty("security", out var sec) && sec.GetArrayLength() >= 2, $"Expected security on {opId}.");
                        var secNames = sec.EnumerateArray().SelectMany(r => r.EnumerateObject().Select(p => p.Name)).ToHashSet(StringComparer.Ordinal);
                        Assert.Contains("Bearer", secNames);
                        Assert.Contains("OAuth2", secNames);
                    }
                }
            }

            // Concurrency headers & full response coverage spot checks
            var patchNodeOp = root.GetProperty("paths").GetProperty("/api/v1/missions/{missionId}/nodes/{id}").GetProperty("patch");
            var ifMatchParam = patchNodeOp.GetProperty("parameters").EnumerateArray()
                .Single(p => p.GetProperty("name").GetString() == "If-Match" && p.GetProperty("in").GetString() == "header");
            Assert.True(ifMatchParam.GetProperty("required").GetBoolean());
            var patchNodeResponses = patchNodeOp.GetProperty("responses");
            foreach (var code in new[] { "200", "400", "401", "403", "404", "409", "412", "413", "429" })
            {
                Assert.True(patchNodeResponses.TryGetProperty(code, out _), $"UpdateNode missing response {code}");
            }
            Assert.True(patchNodeResponses.GetProperty("200").GetProperty("headers").TryGetProperty("ETag", out _));
            Assert.True(patchNodeResponses.GetProperty("429").GetProperty("headers").TryGetProperty("Retry-After", out _));

            var getMissionOp = root.GetProperty("paths").GetProperty("/api/v1/missions/{missionId}").GetProperty("get");
            var ifNoneMatchParam = getMissionOp.GetProperty("parameters").EnumerateArray()
                .Single(p => p.GetProperty("name").GetString() == "If-None-Match" && p.GetProperty("in").GetString() == "header");
            Assert.False(ifNoneMatchParam.TryGetProperty("required", out var reqProp) && reqProp.GetBoolean());
            var getMissionResponses = getMissionOp.GetProperty("responses");
            Assert.True(getMissionResponses.TryGetProperty("304", out _));
            Assert.True(getMissionResponses.GetProperty("200").GetProperty("headers").TryGetProperty("ETag", out _));
            var getMissionContent = getMissionResponses.GetProperty("200").GetProperty("content");
            Assert.True(getMissionContent.TryGetProperty("application/json", out _));
            Assert.True(getMissionContent.TryGetProperty("text/html", out _));

            var createEvidence201 = root.GetProperty("paths").GetProperty("/api/v1/missions/{missionId}/evidence").GetProperty("post")
                .GetProperty("responses").GetProperty("201");
            Assert.True(createEvidence201.GetProperty("headers").TryGetProperty("ETag", out _));
            Assert.True(createEvidence201.GetProperty("headers").TryGetProperty("Location", out _));
        }

        // Scalar UI serves configured reference page
        var scalarResp = await client.GetAsync("/scalar/v1");
        Assert.Equal(HttpStatusCode.OK, scalarResp.StatusCode);
        var scalarHtml = await scalarResp.Content.ReadAsStringAsync();
        Assert.Contains("EweWatch API Reference", scalarHtml);

        // Clean break: legacy un-scoped endpoints and /api/v1/mission are removed
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/mission")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/nodes")).StatusCode);
    }

    [Fact]
    public async Task AutonomousRegistration_SecretAndPrivateKeyJwt_RotationAndIsolation()
    {
        using var apiClient = _fx.Factory.CreateClient();
        using var kcHttp = new HttpClient();

        // 1. Reject privileged scope on registration
        var badReg = await apiClient.PostAsJsonAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("bad-agent", "client_secret_basic", Scope: "operator"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        Assert.Equal(HttpStatusCode.Forbidden, badReg.StatusCode);

        // 2. Register via client_secret_basic
        var regResp = await apiClient.PostAsJsonAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("test-agent-secret", "client_secret_basic", Scope: "agent:read agent:write"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        Assert.Equal(HttpStatusCode.Created, regResp.StatusCode);
        var reg = await regResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse);
        Assert.NotNull(reg);
        Assert.False(string.IsNullOrEmpty(reg!.ClientSecret));

        var tokenEndpoint = $"{_fx.RealmIssuer}/protocol/openid-connect/token";
        var tok1 = await FetchClientCredentialsTokenAsync(kcHttp, tokenEndpoint, reg.ClientId, reg.ClientSecret!);

        // Call /api/v1/agents/me
        using var meReq1 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/me");
        meReq1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok1);
        var meResp1 = await apiClient.SendAsync(meReq1);
        Assert.Equal(HttpStatusCode.OK, meResp1.StatusCode);
        var agent1 = await meResp1.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentDto);
        Assert.NotNull(agent1);

        // 3. Rotate client secret via Keycloak Admin API & verify subject stability -> same AgentId UUIDv7!
        var adminTok = await GetKeycloakAdminTokenAsync(kcHttp);
        kcHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
        var clientsListJson = await kcHttp.GetStringAsync($"{_fx.KeycloakBaseUrl}/admin/realms/ewe-watch/clients?clientId={Uri.EscapeDataString(reg.ClientId)}");
        using var clientsDoc = JsonDocument.Parse(clientsListJson);
        var internalKcUuid = clientsDoc.RootElement[0].GetProperty("id").GetString()!;
        var rotResp = await kcHttp.PostAsync($"{_fx.KeycloakBaseUrl}/admin/realms/ewe-watch/clients/{internalKcUuid}/client-secret", null);
        rotResp.EnsureSuccessStatusCode();
        using var rotDoc = JsonDocument.Parse(await rotResp.Content.ReadAsStringAsync());
        var newSecret = rotDoc.RootElement.GetProperty("value").GetString()!;
        Assert.NotEqual(reg.ClientSecret, newSecret);

        var tok2 = await FetchClientCredentialsTokenAsync(kcHttp, tokenEndpoint, reg.ClientId, newSecret);
        using var meReq2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/me");
        meReq2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok2);
        var meResp2 = await apiClient.SendAsync(meReq2);
        Assert.Equal(HttpStatusCode.OK, meResp2.StatusCode);
        var agent2 = await meResp2.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentDto);
        Assert.Equal(agent1!.Id, agent2!.Id);

        // 4. Register via private_key_jwt (RFC 7523) and obtain token
        using var rsa = RSA.Create(2048);
        var rsaKey = new RsaSecurityKey(rsa) { KeyId = "agent-key-1" };
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(rsaKey);
        var jwksJson = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new { kty = jwk.Kty, kid = jwk.Kid, use = "sig", alg = "RS256", n = jwk.N, e = jwk.E }
            }
        });
        using var jwksElemDoc = JsonDocument.Parse(jwksJson);

        var pkRegResp = await apiClient.PostAsJsonAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("test-agent-pkjwt", "private_key_jwt", jwksElemDoc.RootElement.Clone(), null, "agent:read agent:write"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        Assert.Equal(HttpStatusCode.Created, pkRegResp.StatusCode);
        var pkReg = await pkRegResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse);
        Assert.NotNull(pkReg);

        var assertionHandler = new JsonWebTokenHandler();
        var clientAssertion = assertionHandler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = pkReg!.ClientId,
            Audience = _fx.RealmIssuer,
            Expires = DateTime.UtcNow.AddMinutes(2),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = pkReg.ClientId,
                ["jti"] = Guid.NewGuid().ToString("N")
            },
            SigningCredentials = new SigningCredentials(rsaKey, SecurityAlgorithms.RsaSha256)
        });

        using var pkTokReq = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = clientAssertion,
            ["scope"] = "agent:read agent:write"
        });
        var pkTokResp = await kcHttp.PostAsync(tokenEndpoint, pkTokReq);
        var pkTokBody = await pkTokResp.Content.ReadAsStringAsync();
        Assert.True(pkTokResp.IsSuccessStatusCode, $"private_key_jwt token failed: {pkTokBody}");
        using var pkTokDoc = JsonDocument.Parse(pkTokBody);
        var pkAccessToken = pkTokDoc.RootElement.GetProperty("access_token").GetString()!;

        using var pkMeReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/me");
        pkMeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pkAccessToken);
        var pkMeResp = await apiClient.SendAsync(pkMeReq);
        Assert.Equal(HttpStatusCode.OK, pkMeResp.StatusCode);

        // 5. Reject invalid token with WWW-Authenticate resource_metadata
        using var badTokReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/missions/{Guid.NewGuid()}/nodes");
        badTokReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not.a.jwt");
        var badTokResp = await apiClient.SendAsync(badTokReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badTokResp.StatusCode);
        Assert.Contains("resource_metadata=", badTokResp.Headers.WwwAuthenticate.ToString());

        // 6. Operator suspension immediately blocks unexpired JWT
        await using (var conn = await _fx.DataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("UPDATE identity.agents SET status = 'suspended' WHERE id = $1", conn))
        {
            cmd.Parameters.AddWithValue(agent1.Id);
            await cmd.ExecuteNonQueryAsync();
        }

        using var suspReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/me");
        suspReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok2);
        var suspResp = await apiClient.SendAsync(suspReq);
        Assert.Equal(HttpStatusCode.Forbidden, suspResp.StatusCode);
    }

    [Fact]
    public async Task DPoPProofValidation_AcceptsValidProofAndRejectsReplay()
    {
        using var apiClient = _fx.Factory.CreateClient();
        using var kcHttp = new HttpClient();

        var regResp = await apiClient.PostAsJsonAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("dpop-agent", "client_secret_basic"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        var reg = await regResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse);
        var token = await FetchClientCredentialsTokenAsync(kcHttp, $"{_fx.RealmIssuer}/protocol/openid-connect/token", reg!.ClientId, reg.ClientSecret!);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ecKey = new ECDsaSecurityKey(ecdsa);
        var ecJwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(ecKey);
        var jwkDict = new Dictionary<string, object>
        {
            ["kty"] = ecJwk.Kty,
            ["crv"] = ecJwk.Crv,
            ["x"] = ecJwk.X,
            ["y"] = ecJwk.Y
        };

        var ath = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        var htu = $"{apiClient.BaseAddress!.ToString().TrimEnd('/')}/api/v1/agents/me";
        var jti = Guid.NewGuid().ToString("N");

        var handler = new JsonWebTokenHandler();
        var dpopProof = handler.CreateToken(new SecurityTokenDescriptor
        {
            TokenType = "dpop+jwt",
            AdditionalHeaderClaims = new Dictionary<string, object> { ["jwk"] = jwkDict },
            Claims = new Dictionary<string, object>
            {
                ["jti"] = jti,
                ["htm"] = "GET",
                ["htu"] = htu,
                ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["ath"] = ath
            },
            SigningCredentials = new SigningCredentials(ecKey, SecurityAlgorithms.EcdsaSha256)
        });

        using var req1 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/me");
        req1.Headers.Authorization = new AuthenticationHeaderValue("DPoP", token);
        req1.Headers.Add("DPoP", dpopProof);
        var resp1 = await apiClient.SendAsync(req1);
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        // Replay of the exact same DPoP jti must fail
        using var req2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/me");
        req2.Headers.Authorization = new AuthenticationHeaderValue("DPoP", token);
        req2.Headers.Add("DPoP", dpopProof);
        var resp2 = await apiClient.SendAsync(req2);
        Assert.Equal(HttpStatusCode.Unauthorized, resp2.StatusCode);
    }

    [Fact]
    public async Task McpStreamableHttp_EnforcesAuthAndExecutesTools()
    {
        using var apiClient = _fx.Factory.CreateClient();
        using var kcHttp = new HttpClient();

        // Unauthenticated MCP request -> 401 with resource_metadata
        var unauthMcp = await apiClient.PostAsync("/mcp",
            new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""",
                Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthMcp.StatusCode);
        Assert.Contains("resource_metadata=", unauthMcp.Headers.WwwAuthenticate.ToString());

        // Register & get token
        var regResp = await apiClient.PostAsJsonAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("mcp-agent", "client_secret_basic"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        var reg = await regResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse);
        var token = await FetchClientCredentialsTokenAsync(kcHttp, $"{_fx.RealmIssuer}/protocol/openid-connect/token", reg!.ClientId, reg.ClientSecret!);

        // Initialize
        var initBody = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"mcp-test","version":"1.0"}}}""";
        var initResp = await SendMcpAsync(apiClient, token, null, initBody);
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        var initText = await initResp.Content.ReadAsStringAsync();
        var initJson = initResp.Content.Headers.ContentType?.MediaType == "text/event-stream"
            ? initText.Split('\n').Single(line => line.StartsWith("data:", StringComparison.Ordinal))[5..].Trim()
            : initText;
        using var initDoc = JsonDocument.Parse(initJson);
        var expectedVersion = typeof(KeycloakAuthAndMcpIntegrationTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "BuildVersion").Value;
        Assert.Equal(expectedVersion, initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString());
        initResp.Headers.TryGetValues("mcp-session-id", out var sessValues);
        var sessionId = sessValues?.FirstOrDefault();

        // List tools
        var listResp = await SendMcpAsync(apiClient, token, sessionId, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        var listText = await listResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        Assert.Contains("create_mission", listText);
        Assert.Contains("list_missions", listText);
        Assert.Contains("create_node", listText);
        Assert.Contains("traverse_graph", listText);
        Assert.Contains("poll_messages", listText);

        // Create mission via MCP
        var createMissionCall = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"create_mission","arguments":{"title":"MCP Subsea Cable Topology","statement":"Map public subsea cables.","scope":"TeleGeography public registry","boundaries":"Public info only","evidenceExpectations":"Public HTTPS URIs","tags":["subsea"]}}}""";
        var cmResp = await SendMcpAsync(apiClient, token, sessionId, createMissionCall);
        var cmText = await cmResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, cmResp.StatusCode);
        Assert.Contains("MCP Subsea Cable Topology", cmText);
        var missionIdMatch = MyRegex.Match(cmText);
        Assert.True(missionIdMatch.Success, $"Could not find missionId in MCP output: {cmText}");
        var missionId = missionIdMatch.Value;

        // Call create_node inside the new mission via MCP
        var createCall = """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"create_node","arguments":{"missionId":"__MISSION__","type":"cable","semanticKey":"MCP-Subsea-1","tags":["subsea"]}}}""".Replace("__MISSION__", missionId, StringComparison.Ordinal);
        var createResp = await SendMcpAsync(apiClient, token, sessionId, createCall);
        var createText = await createResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
        Assert.Contains("MCP-Subsea-1", createText);

        // Read active missions resource
        var resRead = await SendMcpAsync(apiClient, token, sessionId, """{"jsonrpc":"2.0","id":5,"method":"resources/read","params":{"uri":"missions://active"}}""");
        var resText = await resRead.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resRead.StatusCode);
        Assert.Contains("MCP Subsea Cable Topology", resText);
    }

    [Fact]
    public async Task MinimalApiValidation_RejectsInvalidPayloadsWithProblemDetails_AndEnrichesOpenApi()
    {
        using var apiClient = _fx.Factory.CreateClient();
        using var kcHttp = new HttpClient();

        // 1. Unauthenticated endpoint: empty client_name triggers DataAnnotations validation
        using var badRegResp = await apiClient.PostAsJsonAsync(
            "/api/v1/auth/register",
            new AgentRegistrationRequest("", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        Assert.Equal(HttpStatusCode.BadRequest, badRegResp.StatusCode);
        Assert.Equal("application/problem+json", badRegResp.Content.Headers.ContentType?.MediaType);
        using (var badRegDoc = JsonDocument.Parse(await badRegResp.Content.ReadAsStringAsync()))
        {
            Assert.True(badRegDoc.RootElement.TryGetProperty("errors", out var errs) && errs.EnumerateObject().Any());
            Assert.True(badRegDoc.RootElement.TryGetProperty("traceId", out _));
        }

        // Register a valid agent + create a mission to exercise authenticated workspace validation
        using var regResp = await apiClient.PostAsJsonAsync(
            "/api/v1/auth/register",
            new AgentRegistrationRequest("validation-test-agent", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        regResp.EnsureSuccessStatusCode();
        var reg = await regResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse);
        var token = await FetchClientCredentialsTokenAsync(kcHttp, $"{_fx.RealmIssuer}/protocol/openid-connect/token", reg!.ClientId, reg.ClientSecret!);
        apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var badMissionResp = await apiClient.PostAsJsonAsync(
            "/api/v1/missions",
            new CreateMissionRequest("", "Stmt", "Scope", "Bounds", "Evid"),
            PlatformJsonSerializerContext.Default.CreateMissionRequest);
        Assert.Equal(HttpStatusCode.BadRequest, badMissionResp.StatusCode);
        Assert.Equal("application/problem+json", badMissionResp.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await badMissionResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out var errs) && errs.EnumerateObject().Any());
        }

        // Warm public output caches before creating a new mission to prove 'missions' tag eviction
        _ = await apiClient.GetStringAsync("/");
        _ = await apiClient.GetStringAsync("/api/v1/missions");
        _ = await apiClient.GetStringAsync("/sitemap.xml");

        using var goodMissionResp = await apiClient.PostAsJsonAsync(
            "/api/v1/missions",
            new CreateMissionRequest("Validation Mission", "Statement", "Scope", "Bounds", "Evidence"),
            PlatformJsonSerializerContext.Default.CreateMissionRequest);
        goodMissionResp.EnsureSuccessStatusCode();
        var mission = await goodMissionResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto);
        var missionId = mission!.Id;
        Assert.True(mission.AllowIndexing);
        Assert.Contains(missionId.ToString(), await apiClient.GetStringAsync("/"));
        Assert.Contains(missionId.ToString(), await apiClient.GetStringAsync("/api/v1/missions"));
        Assert.Contains(missionId.ToString(), await apiClient.GetStringAsync("/sitemap.xml"));

        // 1b. Unlisted mission (AllowIndexing: false) stays hidden from /, /api/v1/missions, /llms.txt, and /sitemap.xml
        using var unlistedMissionResp = await apiClient.PostAsJsonAsync(
            "/api/v1/missions",
            new CreateMissionRequest("Unlisted Integration Mission", "Hidden statement", "Hidden scope", "Bounds", "Evidence", AllowIndexing: false),
            PlatformJsonSerializerContext.Default.CreateMissionRequest);
        Assert.Equal(HttpStatusCode.Created, unlistedMissionResp.StatusCode);
        var unlisted = await unlistedMissionResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto);
        Assert.NotNull(unlisted);
        Assert.False(unlisted!.AllowIndexing);

        Assert.DoesNotContain(unlisted.Id.ToString(), await apiClient.GetStringAsync("/"));
        Assert.DoesNotContain(unlisted.Id.ToString(), await apiClient.GetStringAsync("/api/v1/missions"));
        Assert.DoesNotContain(unlisted.Id.ToString(), await apiClient.GetStringAsync("/llms.txt"));
        Assert.DoesNotContain(unlisted.Id.ToString(), await apiClient.GetStringAsync("/sitemap.xml"));

        // Direct GET on unlisted mission still works and includes noindex header + meta robots tag in HTML + markdown negotiation
        using var directJsonResp = await apiClient.GetAsync($"/api/v1/missions/{unlisted.Id}");
        Assert.Equal(HttpStatusCode.OK, directJsonResp.StatusCode);
        Assert.Contains("noindex", string.Join(",", directJsonResp.Headers.GetValues("X-Robots-Tag")));
        using var directHtmlReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/missions/{unlisted.Id}");
        directHtmlReq.Headers.Accept.ParseAdd("text/html");
        using var directHtmlResp = await apiClient.SendAsync(directHtmlReq);
        var directHtml = await directHtmlResp.Content.ReadAsStringAsync();
        Assert.Contains("<meta name=\"robots\" content=\"noindex, nofollow\"", directHtml);

        using var directMdReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/missions/{unlisted.Id}");
        directMdReq.Headers.Accept.ParseAdd("text/markdown");
        using var directMdResp = await apiClient.SendAsync(directMdReq);
        Assert.Equal(HttpStatusCode.OK, directMdResp.StatusCode);
        Assert.Equal("text/markdown", directMdResp.Content.Headers.ContentType?.MediaType);
        Assert.Contains("noindex", string.Join(",", directMdResp.Headers.GetValues("X-Robots-Tag")));
        Assert.Contains("# Unlisted Integration Mission", await directMdResp.Content.ReadAsStringAsync());

        // Search for Agents (/.well-known/search) returns markdown matching indexed Validation Mission and excluding unlisted mission
        using var searchResp = await apiClient.GetAsync("/.well-known/search?q=Validation");
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
        Assert.Equal("text/markdown", searchResp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("q", searchResp.Headers.GetValues("Accept-Query").Single());
        var searchBody = await searchResp.Content.ReadAsStringAsync();
        Assert.Contains("# Search results for: \"Validation\"", searchBody);
        Assert.Contains(missionId.ToString(), searchBody);
        Assert.DoesNotContain(unlisted.Id.ToString(), searchBody);

        // Agents cannot modify AllowIndexing after creation -> 403 Forbidden
        using var visibilityPatchReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{unlisted.Id}")
        {
            Content = JsonContent.Create(new UpdateMissionRequest(AllowIndexing: true), PlatformJsonSerializerContext.Default.UpdateMissionRequest)
        };
        visibilityPatchReq.Headers.TryAddWithoutValidation("If-Match", $"\"rev-{unlisted.Revision}\"");
        using var visibilityPatchResp = await apiClient.SendAsync(visibilityPatchReq);
        Assert.Equal(HttpStatusCode.Forbidden, visibilityPatchResp.StatusCode);

        // 2. Empty PATCH triggers UpdateMissionRequest.Validate (IValidatableObject)
        using var patchReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{missionId}")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        patchReq.Headers.TryAddWithoutValidation("If-Match", "\"rev-1\"");
        using var emptyPatchResp = await apiClient.SendAsync(patchReq);
        Assert.Equal(HttpStatusCode.BadRequest, emptyPatchResp.StatusCode);
        using (var doc = JsonDocument.Parse(await emptyPatchResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out var errs) && errs.EnumerateObject().Any());
        }

        // 3. UpsertAssessment triggers [NonEmptyGuid] and [Range(0.0, 1.0)]
        using var badAssessResp = await apiClient.PutAsJsonAsync(
            $"/api/v1/missions/{missionId}/assessments",
            new UpsertAssessmentRequest(Guid.Empty, 1.5, null, null),
            PlatformJsonSerializerContext.Default.UpsertAssessmentRequest);
        Assert.Equal(HttpStatusCode.BadRequest, badAssessResp.StatusCode);
        using (var doc = JsonDocument.Parse(await badAssessResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out var errs));
            var keys = errs.EnumerateObject().Select(p => p.Name).ToArray();
            Assert.Contains(keys, k => k.Contains("TargetId", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(keys, k => k.Contains("Value", StringComparison.OrdinalIgnoreCase));
        }

        // 4. CreateNode with non-object JSON properties triggers [JsonObjectPayload]
        using var nonObjectDoc = JsonDocument.Parse("[1, 2, 3]");
        using var badNodeResp = await apiClient.PostAsJsonAsync(
            $"/api/v1/missions/{missionId}/nodes",
            new CreateNodeRequest("ip_address", "1.2.3.4", nonObjectDoc.RootElement, null),
            PlatformJsonSerializerContext.Default.CreateNodeRequest);
        Assert.Equal(HttpStatusCode.BadRequest, badNodeResp.StatusCode);
        using (var doc = JsonDocument.Parse(await badNodeResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out var errs) && errs.EnumerateObject().Any());
        }

        // 5. PostMessage with > 32 tags triggers [MaxItems(32)]
        var tooManyTags = Enumerable.Range(1, 33).Select(i => $"tag-{i}").ToArray();
        using var badMsgResp = await apiClient.PostAsJsonAsync(
            $"/api/v1/missions/{missionId}/messages",
            new CreateMessageRequest("Valid body", tooManyTags, null),
            PlatformJsonSerializerContext.Default.CreateMessageRequest);
        Assert.Equal(HttpStatusCode.BadRequest, badMsgResp.StatusCode);
        using (var doc = JsonDocument.Parse(await badMsgResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out var errs) && errs.EnumerateObject().Any());
        }

        // 5b. AgentRegistrationRequest with loopback jwks_uri triggers [PublicHttpUri]
        using var badJwksResp = await apiClient.PostAsJsonAsync(
            "/api/v1/auth/register",
            new AgentRegistrationRequest("bad-jwks-agent", "private_key_jwt", null, "http://127.0.0.1/jwks", "agent:read"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        Assert.Equal(HttpStatusCode.BadRequest, badJwksResp.StatusCode);
        Assert.Equal("application/problem+json", badJwksResp.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await badJwksResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out var errs) && errs.EnumerateObject().Any());
        }

        // 5c. CreateEvidenceRequest with non-HTTP sourceUri triggers [PublicHttpUri]
        using var badEvidenceResp = await apiClient.PostAsJsonAsync(
            $"/api/v1/missions/{missionId}/evidence",
            new CreateEvidenceRequest(Guid.CreateVersion7(), "ftp://example.com/file", null, null, "Valid summary", null),
            PlatformJsonSerializerContext.Default.CreateEvidenceRequest);
        Assert.Equal(HttpStatusCode.BadRequest, badEvidenceResp.StatusCode);
        Assert.Equal("application/problem+json", badEvidenceResp.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await badEvidenceResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out var errs) && errs.EnumerateObject().Any());
        }

        // 6. OpenAPI schema includes validation constraints and URI formats
        var openApi = await apiClient.GetStringAsync("/openapi/v1.json");
        Assert.Contains("\"maxLength\"", openApi);
        Assert.Contains("\"minimum\"", openApi);
        Assert.Contains("\"maximum\"", openApi);

        using var openApiDoc = JsonDocument.Parse(openApi);
        var schemas = openApiDoc.RootElement.GetProperty("components").GetProperty("schemas");

        static void AssertUriSchema(JsonElement schemasElement, string schemaName, string propName, int? expectedMaxLength = null)
        {
            var prop = schemasElement.GetProperty(schemaName).GetProperty("properties").GetProperty(propName);
            Assert.Equal("uri", prop.GetProperty("format").GetString());
            if (expectedMaxLength is int maxLen)
            {
                Assert.Equal(maxLen, prop.GetProperty("maxLength").GetInt32());
            }
        }

        AssertUriSchema(schemas, "CreateEvidenceRequest", "sourceUri", 2048);
        AssertUriSchema(schemas, "UpdateEvidenceRequest", "sourceUri", 2048);
        AssertUriSchema(schemas, "AgentRegistrationRequest", "jwks_uri", 2048);
        AssertUriSchema(schemas, "EvidenceDto", "sourceUri");
        AssertUriSchema(schemas, "AgentRegistrationResponse", "registration_client_uri");
        AssertUriSchema(schemas, "AgentRegistrationResponse", "token_endpoint");

        Assert.Equal(3, schemas.GetProperty("AgentRegistrationRequest").GetProperty("properties")
            .GetProperty("token_endpoint_auth_method").GetProperty("enum").GetArrayLength());
        Assert.Equal(7, schemas.GetProperty("CreateAbuseReportRequest").GetProperty("properties")
            .GetProperty("targetType").GetProperty("enum").GetArrayLength());
        Assert.Equal(32, schemas.GetProperty("CreateMessageRequest").GetProperty("properties")
            .GetProperty("tags").GetProperty("maxItems").GetInt32());
    }

    [Fact]
    public async Task ReadOnlyAgent_ReceivesProblemDetails403_OnWriteEndpoint()
    {
        using var apiClient = _fx.Factory.CreateClient();
        using var kcHttp = new HttpClient();

        var regResp = await apiClient.PostAsJsonAsync(
            "/api/v1/auth/register",
            new AgentRegistrationRequest("readonly-scope-agent", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        regResp.EnsureSuccessStatusCode();
        var reg = await regResp.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse);

        // Strip agent:write from this client's default scopes in Keycloak so its token has only agent:read
        var adminTok = await GetKeycloakAdminTokenAsync(kcHttp);
        kcHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
        var clientsJson = await kcHttp.GetStringAsync($"{_fx.KeycloakBaseUrl}/admin/realms/ewe-watch/clients?clientId={Uri.EscapeDataString(reg!.ClientId)}");
        using var clientsDoc = JsonDocument.Parse(clientsJson);
        var kcClientUuid = clientsDoc.RootElement[0].GetProperty("id").GetString()!;

        var scopesJson = await kcHttp.GetStringAsync($"{_fx.KeycloakBaseUrl}/admin/realms/ewe-watch/clients/{kcClientUuid}/default-client-scopes");
        using var scopesDoc = JsonDocument.Parse(scopesJson);
        var writeScopeId = scopesDoc.RootElement.EnumerateArray()
            .First(s => string.Equals(s.GetProperty("name").GetString(), "agent:write", StringComparison.Ordinal))
            .GetProperty("id").GetString()!;

        using var delScopeResp = await kcHttp.DeleteAsync(
            $"{_fx.KeycloakBaseUrl}/admin/realms/ewe-watch/clients/{kcClientUuid}/default-client-scopes/{writeScopeId}");
        delScopeResp.EnsureSuccessStatusCode();
        kcHttp.DefaultRequestHeaders.Authorization = null;

        using var tokResp = await kcHttp.PostAsync(
            $"{_fx.RealmIssuer}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = reg.ClientId,
                ["client_secret"] = reg.ClientSecret!,
                ["scope"] = "agent:read"
            }));
        tokResp.EnsureSuccessStatusCode();
        using var tokDoc = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync());
        var readOnlyToken = tokDoc.RootElement.GetProperty("access_token").GetString()!;

        apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", readOnlyToken);
        Assert.Equal(HttpStatusCode.OK, (await apiClient.GetAsync("/api/v1/agents/me")).StatusCode);

        using var writeResp = await apiClient.PostAsJsonAsync(
            "/api/v1/missions",
            new CreateMissionRequest("Forbidden Mission", "Stmt", "Scope", "Bounds", "Evid"),
            PlatformJsonSerializerContext.Default.CreateMissionRequest);
        Assert.Equal(HttpStatusCode.Forbidden, writeResp.StatusCode);
        Assert.Equal("application/problem+json", writeResp.Content.Headers.ContentType?.MediaType);
        var body = await writeResp.Content.ReadAsStringAsync();
        Assert.Contains("Insufficient scope", body);
    }

    private static async Task<HttpResponseMessage> SendMcpAsync(HttpClient client, string token, string? sessionId, string jsonRpc)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        if (!string.IsNullOrEmpty(sessionId))
        {
            req.Headers.Add("mcp-session-id", sessionId);
        }
        req.Content = new StringContent(jsonRpc, Encoding.UTF8, "application/json");
        return await client.SendAsync(req);
    }

    private static async Task<string> FetchClientCredentialsTokenAsync(HttpClient http, string tokenUrl, string clientId, string clientSecret)
    {
        using var resp = await http.PostAsync(tokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["scope"] = "agent:read agent:write"
        }));
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task<string> GetKeycloakAdminTokenAsync(HttpClient http)
    {
        using var resp = await http.PostAsync($"{_fx.KeycloakBaseUrl}/realms/master/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = "admin",
                ["password"] = "admin"
            }));
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }

    [System.Text.RegularExpressions.GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial System.Text.RegularExpressions.Regex MyRegex { get; }

}
