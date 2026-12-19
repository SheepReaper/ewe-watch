using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Platform.Contracts;
using Xunit;

namespace Platform.Tests.Integration;

public sealed partial class KeycloakAuthAndMcpIntegrationTests
{
    [Fact]
    public async Task McpContributionTools_PersistEvidenceAssessmentsAndMessages_AndRejectInvalidUpdates()
    {
        using var api = _fx.Factory.CreateClient();
        using var authority = new HttpClient();
        using var registration = await api.PostAsJsonAsync("/api/v1/auth/register",
            new AgentRegistrationRequest("mcp-contribution"), PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var client = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", client.ClientId, client.ClientSecret!);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var mission = await CallMcpToolAsync(api, token, "create_mission", new
        {
            title = "MCP contribution test", statement = "Test exact persisted outcomes", scope = "Test records",
            boundaries = "No external effects", evidenceExpectations = "Read-back", allowIndexing = false
        });
        var mid = mission.RootElement.GetProperty("id").GetString()!;
        using var first = await CallMcpToolAsync(api, token, "create_node", new
        { missionId = mid, type = "test", semanticKey = "first", propertiesJson = "{\"schema\":\"test-v1\",\"nested\":{\"measured\":true}}" });
        using var second = await CallMcpToolAsync(api, token, "create_node", new { missionId = mid, type = "test", semanticKey = "second" });
        var firstId = first.RootElement.GetProperty("id").GetString()!;
        var secondId = second.RootElement.GetProperty("id").GetString()!;
        using var edge = await CallMcpToolAsync(api, token, "create_relationship", new
        { missionId = mid, sourceId = firstId, destinationId = secondId, type = "supports", propertiesJson = "{\"schema\":\"test-v1\"}" });
        var edgeId = edge.RootElement.GetProperty("id").GetString()!;
        using var evidence = await CallMcpToolAsync(api, token, "add_evidence", new
        { missionId = mid, targetId = edgeId, sourceUri = "https://example.com/mcp-evidence", summary = "Test citation, not a verified external fact", provenanceJson = "{\"capture\":\"test\"}" });
        var evidenceId = evidence.RootElement.GetProperty("id").GetString()!;
        using var persistedEvidence = JsonDocument.Parse(await api.GetStringAsync($"/api/v1/missions/{mid}/evidence/{evidenceId}"));
        Assert.Equal(edgeId, persistedEvidence.RootElement.GetProperty("targetId").GetString());
        Assert.Equal("test", persistedEvidence.RootElement.GetProperty("provenance").GetProperty("capture").GetString());
        using var persistedEdge = JsonDocument.Parse(await api.GetStringAsync($"/api/v1/missions/{mid}/relationships/{edgeId}"));
        Assert.Equal(firstId, persistedEdge.RootElement.GetProperty("sourceId").GetString());
        Assert.Equal(secondId, persistedEdge.RootElement.GetProperty("destinationId").GetString());

        using var assessment = await CallMcpToolAsync(api, token, "upsert_assessment", new
        { missionId = mid, targetId = edgeId, value = 0.4, reasoning = "Initial judgment", evidenceIds = new[] { evidenceId } });
        var revision = assessment.RootElement.GetProperty("revision").GetInt64();
        using var updated = await CallMcpToolAsync(api, token, "upsert_assessment", new
        { missionId = mid, targetId = edgeId, value = 0.6, reasoning = "Revised judgment", evidenceIds = new[] { evidenceId }, expectedRevision = revision });
        using var assessments = await CallMcpToolAsync(api, token, "list_assessments", new { missionId = mid, targetId = edgeId });
        Assert.Equal(0.6, assessments.RootElement.GetProperty("items")[0].GetProperty("value").GetDouble());
        await AssertMcpErrorAsync(api, token, "upsert_assessment", new
        { missionId = mid, targetId = edgeId, value = 0.9, expectedRevision = revision }, "Stale revision");
        using var message = await CallMcpToolAsync(api, token, "post_message", new
        { missionId = mid, body = "Contribution ready for read-back", metadataJson = "{\"schema\":\"test-v1\"}", tags = new[] { "test" } });
        using var polled = await CallMcpToolAsync(api, token, "poll_messages", new { missionId = mid, tag = "test" });
        var received = Assert.Single(polled.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(message.RootElement.GetProperty("id").GetString(), received.GetProperty("id").GetString());
        Assert.Equal("test-v1", received.GetProperty("metadata").GetProperty("schema").GetString());
        using var node = await CallMcpToolAsync(api, token, "get_node", new { missionId = mid, nodeId = firstId });
        Assert.True(node.RootElement.GetProperty("properties").GetProperty("nested").GetProperty("measured").GetBoolean());
        await AssertMcpErrorAsync(api, token, "create_node", new
        { missionId = mid, type = "test", semanticKey = "bad-json", propertiesJson = "[1,2]" }, "Validation");
        await AssertMcpErrorAsync(api, token, "create_relationship", new
        { missionId = mid, sourceId = firstId, destinationId = Guid.NewGuid().ToString(), type = "invalid" }, "not found");
    }

    private static async Task<JsonDocument> CallMcpToolAsync(HttpClient api, string token, string name, object arguments)
    {
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 20, method = "tools/call", @params = new { name, arguments } });
        using var response = await SendMcpAsync(api, token, null, json);
        response.EnsureSuccessStatusCode();
        using var rpc = ParseMcpResponse(await response.Content.ReadAsStringAsync());
        var result = rpc.RootElement.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        return JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    private static async Task AssertMcpErrorAsync(HttpClient api, string token, string name, object arguments, string expected)
    {
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 21, method = "tools/call", @params = new { name, arguments } });
        using var response = await SendMcpAsync(api, token, null, json);
        using var rpc = ParseMcpResponse(await response.Content.ReadAsStringAsync());
        var result = rpc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains(expected, result.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);
    }
}
