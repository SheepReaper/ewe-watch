using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using ModelContextProtocol.Client;
using ModelContextProtocol.Server;

using Platform.Contracts;

using Xunit;

namespace Platform.Tests.Integration;

public sealed partial class KeycloakAuthAndMcpIntegrationTests
{
    [Theory]
    [InlineData("https://untrusted.example")]
    [InlineData("null")]
    [InlineData("http://localhost/path")]
    [InlineData("http://localhost?x=1")]
    public async Task McpStreamableHttp_RejectsInvalidOrigin(string origin)
    {
        using var api = _fx.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", System.Text.Encoding.UTF8, "application/json");
        using var response = await api.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        using var allowed = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        allowed.Headers.TryAddWithoutValidation("Origin", "http://localhost");
        allowed.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", System.Text.Encoding.UTF8, "application/json");
        using var allowedResponse = await api.SendAsync(allowed);
        Assert.Equal(HttpStatusCode.Unauthorized, allowedResponse.StatusCode);

        using var defaultPort = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        defaultPort.Headers.TryAddWithoutValidation("Origin", "http://localhost:80");
        defaultPort.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", System.Text.Encoding.UTF8, "application/json");
        using var defaultPortResponse = await api.SendAsync(defaultPort);
        Assert.Equal(HttpStatusCode.Unauthorized, defaultPortResponse.StatusCode);
    }

    [Theory]
    [InlineData("agent:read", "agent:read")]
    [InlineData("agent:read agent:write", "agent:read")]
    [InlineData("agent:read agent:write", "agent:read agent:write")]
    public async Task RegistrationAndTokenScopes_RespectRequestedPermissions(string registrationScope, string tokenScope)
    {
        using var logs = new McpTestLogProvider();
        using var factory = _fx.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(logs);
            });
            builder.ConfigureServices(services => services.AddMcpServer().WithTools<McpTestTools>());
        });
        using var api = factory.CreateClient();
        using var authority = new HttpClient();
        using var registration = await api.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("least-privilege", Scope: registrationScope),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        Assert.True(registration.IsSuccessStatusCode, await registration.Content.ReadAsStringAsync());
        var client = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        Assert.Equal(registrationScope.Split(' ').Order(), client.Scope.Split(' ').Order());
        using var tokenResponse = await authority.PostAsync($"{_fx.RealmIssuer}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = client.ClientId,
                ["client_secret"] = client.ClientSecret!, ["scope"] = tokenScope
            }));
        tokenResponse.EnsureSuccessStatusCode();
        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
        Assert.Equal(tokenScope.Split(' ').Order(), tokenJson.RootElement.GetProperty("scope").GetString()!.Split(' ').Order());
        var token = tokenJson.RootElement.GetProperty("access_token").GetString()!;
        using var read = await SendMcpAsync(api, token, null,
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_missions","arguments":{}}}""");
        using var readRpc = ParseMcpResponse(await read.Content.ReadAsStringAsync());
        Assert.True(readRpc.RootElement.TryGetProperty("result", out _), readRpc.RootElement.ToString());
        Assert.False(readRpc.RootElement.GetProperty("result").TryGetProperty("isError", out var readError) && readError.GetBoolean());

        if (tokenScope == "agent:read")
        {
            // Every mutation must reject the actual read-only token before touching any mission.
            var id = Guid.NewGuid().ToString();
            var cases = new Dictionary<string, JsonObject>
            {
                ["create_mission"] = new() { ["title"] = "denied", ["statement"] = "test", ["scope"] = "test", ["boundaries"] = "test", ["evidenceExpectations"] = "test", ["idempotencyKey"] = Guid.NewGuid().ToString("N") },
                ["update_mission"] = new() { ["missionId"] = id, ["expectedRevision"] = 1, ["idempotencyKey"] = Guid.NewGuid().ToString("N") },
                ["create_node"] = new() { ["missionId"] = id, ["type"] = "test", ["semanticKey"] = "denied", ["idempotencyKey"] = Guid.NewGuid().ToString("N") },
                ["update_node"] = new() { ["missionId"] = id, ["nodeId"] = id, ["expectedRevision"] = 1, ["idempotencyKey"] = Guid.NewGuid().ToString("N") },
                ["create_relationship"] = new() { ["missionId"] = id, ["sourceId"] = id, ["destinationId"] = id, ["type"] = "test", ["idempotencyKey"] = Guid.NewGuid().ToString("N") },
                ["add_evidence"] = new() { ["missionId"] = id, ["targetId"] = id, ["sourceUri"] = "https://example.com", ["summary"] = "test", ["idempotencyKey"] = Guid.NewGuid().ToString("N") },
                ["upsert_assessment"] = new() { ["missionId"] = id, ["targetId"] = id, ["value"] = 0.5, ["idempotencyKey"] = Guid.NewGuid().ToString("N") },
                ["post_message"] = new() { ["missionId"] = id, ["body"] = "denied", ["idempotencyKey"] = Guid.NewGuid().ToString("N") }
            };
            foreach (var (name, arguments) in cases)
            {
                var json = McpCallJson(2, name, arguments);
                using var response = await SendMcpAsync(api, token, null, json);
                using var rpc = ParseMcpResponse(await response.Content.ReadAsStringAsync());
                Assert.True(rpc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
                Assert.Contains("Insufficient scope", rpc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
            }
            Assert.DoesNotContain(logs.Exceptions, ex => ex.Message.Contains("Insufficient scope", StringComparison.Ordinal));

            using var unexpected = await SendMcpAsync(api, token, null,
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"test_unexpected_error","arguments":{}}}""");
            using var error = ParseMcpResponse(await unexpected.Content.ReadAsStringAsync());
            var result = error.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("isError").GetBoolean());
            Assert.DoesNotContain("private MCP test exception", result.ToString());
            Assert.Contains(logs.Exceptions, ex => ex is InvalidOperationException && ex.Message == "private MCP test exception");
        }

        if (registrationScope == "agent:read")
        {
            using var escalation = await authority.PostAsync($"{_fx.RealmIssuer}/protocol/openid-connect/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials", ["client_id"] = client.ClientId,
                    ["client_secret"] = client.ClientSecret!, ["scope"] = "agent:read agent:write"
                }));
            Assert.Equal(HttpStatusCode.BadRequest, escalation.StatusCode);
        }
    }

    [Fact]
    public async Task McpCapabilitiesAndSafetyHints_MatchDiscoveryAndActualMethods()
    {
        using var api = _fx.Factory.CreateClient();
        using var authority = new HttpClient();
        using var registration = await api.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("mcp-metadata"), PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        Assert.True(registration.IsSuccessStatusCode, await registration.Content.ReadAsStringAsync());
        var client = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", client.ClientId, client.ClientSecret!);
        using var initialize = await SendMcpAsync(api, token, null,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"metadata-test","version":"1"}}}""");
        using var init = ParseMcpResponse(await initialize.Content.ReadAsStringAsync());
        using var card = JsonDocument.Parse(await api.GetStringAsync("/.well-known/mcp/server-card.json"));
        var advertised = card.RootElement.GetProperty("capabilities").EnumerateObject().Select(static p => p.Name).Order();
        Assert.True(init.RootElement.TryGetProperty("result", out _), init.RootElement.ToString());
        var serverVersion = init.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString();
        Assert.Equal(serverVersion, card.RootElement.GetProperty("serverInfo").GetProperty("version").GetString());
        Assert.Equal(serverVersion, card.RootElement.GetProperty("version").GetString());
        var actual = init.RootElement.GetProperty("result").GetProperty("capabilities").EnumerateObject().Select(static p => p.Name).Order();
        Assert.Equal(actual, advertised);
        using var response = await SendMcpAsync(api, token, null, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        using var list = ParseMcpResponse(await response.Content.ReadAsStringAsync());
        var readOnly = new HashSet<string> { "list_missions", "get_mission", "search_nodes", "get_node", "traverse_graph", "find_connections", "list_assessments", "poll_messages" };
        foreach (var tool in list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray())
        {
            var hints = tool.GetProperty("annotations");
            var isRead = readOnly.Contains(tool.GetProperty("name").GetString()!);
            Assert.Equal(isRead, hints.GetProperty("readOnlyHint").GetBoolean());
            Assert.Equal(isRead || tool.GetProperty("name").GetString() is "create_mission" or "update_mission" or "post_message" or "create_node" or "update_node" or "create_relationship" or "add_evidence" or "upsert_assessment",
                hints.GetProperty("idempotentHint").GetBoolean());
            Assert.False(hints.GetProperty("openWorldHint").GetBoolean());
            if (isRead) Assert.False(hints.GetProperty("destructiveHint").GetBoolean());
        }
    }

    private static JsonDocument ParseMcpResponse(string body)
    {
        var data = body.Split('\n').Where(static line => line.StartsWith("data:", StringComparison.Ordinal))
            .Select(static line => line[5..].Trim());
        return JsonDocument.Parse(body.TrimStart().StartsWith('{') ? body : string.Join('\n', data));
    }

    private sealed class McpTestLogProvider : ILoggerProvider
    {
        public ConcurrentQueue<Exception> Exceptions { get; } = new();

        public ILogger CreateLogger(string categoryName) => new McpTestLogger(Exceptions);
        public void Dispose() { }
    }

    [McpServerToolType]
    public sealed class McpTestTools
    {
        [McpServerTool(Name = "test_unexpected_error")]
        public static string ThrowUnexpected() => throw new InvalidOperationException("private MCP test exception");
    }

    private sealed class McpTestLogger(ConcurrentQueue<Exception> exceptions) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error && exception is not null) exceptions.Enqueue(exception);
        }
    }

    [Fact]
    public async Task StandardMcpClient_ConnectsDiscoversAndReadsWithReadOnlyCredentials()
    {
        using var api = _fx.Factory.CreateClient();
        using var authority = new HttpClient();
        using var registration = await api.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("standard-mcp-client", Scope: "agent:read"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var identity = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        using var tokenResponse = await authority.PostAsync($"{_fx.RealmIssuer}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = identity.ClientId,
                ["client_secret"] = identity.ClientSecret!, ["scope"] = "agent:read"
            }));
        tokenResponse.EnsureSuccessStatusCode();
        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
        var token = tokenJson.RootElement.GetProperty("access_token").GetString()!;
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(api.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" }
        }, api, ownsHttpClient: false);
        await using var mcp = await McpClient.CreateAsync(transport);
        var tools = await mcp.ListToolsAsync();
        Assert.Contains(tools, static t => t.Name == "list_missions");
        var resources = await mcp.ListResourcesAsync();
        Assert.Contains(resources, static r => r.Uri == "docs://api");
        var read = await mcp.CallToolAsync("list_missions", new Dictionary<string, object?> { ["limit"] = 1 });
        Assert.NotEqual(true, read.IsError);
        var guide = await mcp.ReadResourceAsync("docs://api");
        Assert.Single(guide.Contents);
    }

    [Fact]
    public async Task PublicMcpGuide_IsPackagedAndLinkedWithoutRequiringAnAgent()
    {
        using var api = _fx.Factory.CreateClient();
        using var response = await api.GetAsync("/mcp.md");
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/markdown", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.Public);
        var guide = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("{{baseUrl}}", guide);
        Assert.Contains("http://localhost/api/v1/auth/register", guide);
        Assert.Contains("client_credentials", guide);
        Assert.Contains("not a per-mission confidentiality boundary", guide);
        var llms = await api.GetStringAsync("/llms.txt");
        Assert.Contains("http://localhost/mcp.md", llms);
        var card = await api.GetFromJsonAsync("/.well-known/mcp/server-card.json", PlatformJsonSerializerContext.Default.McpServerCard);
        Assert.Equal("http://localhost/mcp.md", card!.Documentation.McpGuide);
    }
}
