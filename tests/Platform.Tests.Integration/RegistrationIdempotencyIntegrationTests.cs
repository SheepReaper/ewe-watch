using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Platform.Api.Auth;
using Platform.Contracts;
using Platform.Core;
using Platform.Tests.Shared;

using Polly.Timeout;

using Xunit;

namespace Platform.Tests.Integration;

public sealed partial class KeycloakAuthAndMcpIntegrationTests
{
    [Fact]
    public async Task Registration_RequiresKey_AndCanonicalizesObjectProperties()
    {
        using var api = _fx.Factory.CreateClient();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await api.PostAsJsonAsync("/api/v1/auth/register",
                new AgentRegistrationRequest("missing-key", "client_secret_post"),
                PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains("Idempotency-Key", problem.RootElement.GetProperty("detail").GetString());
        }

        using var profile = JsonDocument.Parse("{}");
        using var unauthorized = await SendProfileUpdateAsync(
            api, null, new UpdateAgentProfileRequest("unregistered", profile.RootElement));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.NotEmpty(unauthorized.Headers.WwwAuthenticate);

        using var openApi = JsonDocument.Parse(await api.GetStringAsync("/openapi/v1.json"));
        var parameters = openApi.RootElement.GetProperty("paths").GetProperty("/api/v1/auth/register")
            .GetProperty("post").GetProperty("parameters");
        var header = Assert.Single(parameters.EnumerateArray(), item =>
            item.GetProperty("name").GetString() == "Idempotency-Key");
        Assert.True(header.GetProperty("required").GetBoolean());

        Assert.Equal(
            Idempotency.Fingerprint("""{"z":[{"b":2,"a":1}],"a":true}"""),
            Idempotency.Fingerprint("""{"a":true,"z":[{"a":1,"b":2}]}"""));
        Assert.NotEqual(
            Idempotency.Fingerprint("""{"a":[1,2]}"""),
            Idempotency.Fingerprint("""{"a":[2,1]}"""));
    }

    [Fact]
    public async Task Registration_ConcurrentReplicasDispatchOnce_AndRejectMismatchedReuse()
    {
        var counter = new RegistrationCounter();
        await using var first = _fx.Factory.WithWebHostBuilder(builder => AddRegistrationCounter(builder, counter));
        await using var second = _fx.Factory.WithWebHostBuilder(builder => AddRegistrationCounter(builder, counter));
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        var key = Guid.NewGuid().ToString("N");
        var request = new AgentRegistrationRequest($"once-{Guid.NewGuid():N}", "client_secret_post");
        var responses = await Task.WhenAll(SendRegistrationAsync(a, key, request), SendRegistrationAsync(b, key, request));
        try
        {
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            Assert.Equal(1, counter.Calls);

            var created = await responses.Single(response => response.StatusCode == HttpStatusCode.Created)
                .Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse);
            Assert.False(string.IsNullOrEmpty(created!.ClientSecret));
            await using (var ledger = _fx.DataSource.CreateCommand("""
                SELECT row_to_json(attempt)::text FROM identity.registration_attempts AS attempt
                WHERE idempotency_key = $1
                """))
            {
                ledger.Parameters.AddWithValue(key);
                var stored = (string)(await ledger.ExecuteScalarAsync())!;
                Assert.DoesNotContain(created.ClientSecret, stored, StringComparison.Ordinal);
            }

            using var replay = await SendRegistrationAsync(b, key, request with { Scope = "agent:write agent:read" });
            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
            Assert.Contains("registration-completed", await replay.Content.ReadAsStringAsync());

            using var mismatch = await SendRegistrationAsync(a, key, request with { ClientName = "different-name" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            Assert.Contains("idempotency-conflict", await mismatch.Content.ReadAsStringAsync());
            Assert.Equal(1, counter.Calls);

            await using (var expire = _fx.DataSource.CreateCommand("""
                UPDATE identity.registration_attempts SET expires_at = now() - interval '1 second'
                WHERE idempotency_key = $1
                """))
            {
                expire.Parameters.AddWithValue(key);
                await expire.ExecuteNonQueryAsync();
            }
            using var afterExpiry = await SendRegistrationAsync(a, key, request);
            Assert.Equal(HttpStatusCode.Created, afterExpiry.StatusCode);
            Assert.Equal(2, counter.Calls);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task Registration_CompletionFailureRollsBackReservationAndNameTogether()
    {
        var attempts = new RegistrationAttempts(_fx.DataSource);
        var key = Guid.NewGuid().ToString("N");
        var fingerprint = Idempotency.Fingerprint("""{"name":"rollback"}""");
        var reservation = await attempts.ReserveAsync(key, fingerprint, CancellationToken.None);
        var clientId = Guid.NewGuid().ToString("N");

        await Assert.ThrowsAsync<PostgresException>(() =>
            attempts.CompleteAsync(key, reservation.AttemptId, _fx.RealmIssuer, clientId, "invalid\0name", CancellationToken.None));

        var retry = await attempts.ReserveAsync(key, fingerprint, CancellationToken.None);
        Assert.Equal(RegistrationAttemptStatus.Pending, retry.Status);
        await using var find = _fx.DataSource.CreateCommand("""
            SELECT COUNT(*) FROM identity.registered_client_names WHERE issuer = $1 AND client_id = $2
            """);
        find.Parameters.AddWithValue(_fx.RealmIssuer);
        find.Parameters.AddWithValue(clientId);
        Assert.Equal(0L, (long)(await find.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registration_LostAuthorityResponseRemainsIndeterminateAcrossReplicas(bool timeout)
    {
        var counter = new RegistrationCounter { DropResponse = true, ThrowTimeout = timeout };
        await using var first = _fx.Factory.WithWebHostBuilder(builder =>
        {
            builder.SuppressConsoleExceptions((_, exception) =>
                exception is TimeoutRejectedException { Message: "Simulated authority timeout." } or
                HttpRequestException { Message: "Simulated lost authority response." });
            AddRegistrationCounter(builder, counter);
        });
        await using var second = _fx.Factory.WithWebHostBuilder(builder => AddRegistrationCounter(builder, counter));
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        var key = Guid.NewGuid().ToString("N");
        var request = new AgentRegistrationRequest($"lost-{Guid.NewGuid():N}", "client_secret_post");

        using var initial = await SendRegistrationAsync(a, key, request);
        Assert.Equal(HttpStatusCode.BadGateway, initial.StatusCode);
        Assert.Contains("registration-indeterminate", await initial.Content.ReadAsStringAsync());

        using var retry = await SendRegistrationAsync(b, key, request);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Contains("registration-indeterminate", await retry.Content.ReadAsStringAsync());
        Assert.Equal(1, counter.Calls);
    }

    private static void AddRegistrationCounter(TestHostBuilder builder, RegistrationCounter counter) =>
        builder.ConfigureServices(services =>
            services.AddHttpClient("keycloak").AddHttpMessageHandler(() => new RegistrationCountingHandler(counter)));

    private static async Task<HttpResponseMessage> SendRegistrationAsync(
        HttpClient client, string key, AgentRegistrationRequest body)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/register");
        message.Headers.Add("Idempotency-Key", key);
        message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        return await client.SendAsync(message);
    }

    private sealed class RegistrationCounter
    {
        public int Calls;
        public bool DropResponse;
        public bool ThrowTimeout;
    }

    private sealed class RegistrationCountingHandler(RegistrationCounter counter) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post ||
                !request.RequestUri!.AbsolutePath.EndsWith("/clients-registrations/openid-connect", StringComparison.Ordinal))
                return await base.SendAsync(request, ct);

            Interlocked.Increment(ref counter.Calls);
            var response = await base.SendAsync(request, ct);
            if (!counter.DropResponse) return response;
            response.Dispose();
            if (counter.ThrowTimeout) throw new TimeoutRejectedException("Simulated authority timeout.");
            throw new HttpRequestException("Simulated lost authority response.");
        }
    }
}
