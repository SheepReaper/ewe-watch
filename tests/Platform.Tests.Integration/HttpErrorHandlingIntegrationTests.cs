using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Platform.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Xunit;

namespace Platform.Tests.Integration;

public sealed class HttpErrorHandlingIntegrationTests
{
    [Theory]
    [InlineData("/.well-known/oauth-authorization-server/realms/wrong", "application/json")]
    [InlineData("/.well-known/oauth-authorization-server/realms/wrong", "text/plain")]
    [InlineData("/test-missing-endpoint", "application/json")]
    [InlineData("/test-missing-endpoint", "text/plain")]
    public async Task PublicEmptyErrors_ReturnProblemDetails(string path, string accept)
    {
        using var factory = new TestApplicationFactory().WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.ClearProviders()));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd(accept);

        using var response = await client.SendAsync(request);
        await AssertProblemAsync(response, HttpStatusCode.NotFound);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(path, body.RootElement.GetProperty("instance").GetString());
    }

    [Fact]
    public async Task PublicMethodNotAllowed_ReturnsProblemDetailsAndPreservesAllowHeader()
    {
        using var factory = new TestApplicationFactory().WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.ClearProviders()));
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/health/live", null);

        await AssertProblemAsync(response, HttpStatusCode.MethodNotAllowed);
        Assert.Contains("GET", response.Content.Headers.Allow);
    }

    [Fact]
    public async Task ApiErrors_ReturnProblemDetailsForUnhandledExceptionsAndEmptyStatusCodes()
    {
        using var factory = new TestApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureServices(services => services.AddTransient<IStartupFilter, ThrowingEndpointFilter>());
            builder.ConfigureLogging(logging => logging.ClearProviders());
        });
        using var client = factory.CreateClient();

        using var exception = await client.GetAsync("/api/test-unhandled-exception");
        await AssertProblemAsync(exception, HttpStatusCode.InternalServerError);
        Assert.DoesNotContain("private test exception", await exception.Content.ReadAsStringAsync());

        using var notFound = await client.GetAsync("/api/test-missing-endpoint");
        await AssertProblemAsync(notFound, HttpStatusCode.NotFound);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.TryAddWithoutValidation("Origin", "https://untrusted.example");
        using var forbidden = await client.SendAsync(request);
        await AssertProblemAsync(forbidden, HttpStatusCode.Forbidden);

        using var plainRequest = new HttpRequestMessage(HttpMethod.Get, "/api/test-unhandled-exception");
        plainRequest.Headers.Accept.ParseAdd("text/plain");
        using var plainResponse = await client.SendAsync(plainRequest);
        await AssertProblemAsync(plainResponse, HttpStatusCode.InternalServerError);

        using var unauthorizedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/me");
        unauthorizedRequest.Headers.Accept.ParseAdd("text/plain");
        using var unauthorized = await client.SendAsync(unauthorizedRequest);
        await AssertProblemAsync(unauthorized, HttpStatusCode.Unauthorized);
        Assert.NotEmpty(unauthorized.Headers.WwwAuthenticate);

        using var missingRequest = new HttpRequestMessage(HttpMethod.Get, "/api/test-missing-endpoint");
        missingRequest.Headers.Accept.ParseAdd("text/plain");
        using var missing = await client.SendAsync(missingRequest);
        await AssertProblemAsync(missing, HttpStatusCode.NotFound);

        using var invalidRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/register");
        invalidRequest.Headers.Accept.ParseAdd("text/plain");
        invalidRequest.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var invalid = await client.SendAsync(invalidRequest);
        await AssertProblemAsync(invalid, HttpStatusCode.BadRequest);
        using var validation = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
        Assert.True(validation.RootElement.TryGetProperty("errors", out _));
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((int)status, body.RootElement.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrEmpty(body.RootElement.GetProperty("traceId").GetString()));
    }

    private sealed class ThrowingEndpointFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path == "/api/test-unhandled-exception")
                {
                    throw new InvalidOperationException("private test exception");
                }
                await nextMiddleware(context);
            });
        };
    }
}
