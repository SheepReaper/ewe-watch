using System.Text.Json.Serialization.Metadata;

using Platform.Contracts;

namespace Platform.Tests.Integration;

internal static class TestHttpClientExtensions
{
    internal static async Task<HttpResponseMessage> PostRegistrationAsync(
        this HttpClient client, string path, AgentRegistrationRequest body,
        JsonTypeInfo<AgentRegistrationRequest> jsonTypeInfo)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        request.Content = JsonContent.Create(body, jsonTypeInfo);
        return await client.SendAsync(request);
    }

    internal static async Task<HttpResponseMessage> PostMissionAsync(
        this HttpClient client, string path, CreateMissionRequest body,
        JsonTypeInfo<CreateMissionRequest> jsonTypeInfo)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        request.Content = JsonContent.Create(body, jsonTypeInfo);
        return await client.SendAsync(request);
    }
}
