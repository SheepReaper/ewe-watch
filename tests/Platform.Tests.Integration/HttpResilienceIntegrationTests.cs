using System.Net;

using Platform.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Xunit;

namespace Platform.Tests.Integration;

public sealed class HttpResilienceIntegrationTests
{
    [Theory]
    [InlineData("GET", 2, HttpStatusCode.OK)]
    [InlineData("POST", 1, HttpStatusCode.ServiceUnavailable)]
    [InlineData("PUT", 1, HttpStatusCode.ServiceUnavailable)]
    [InlineData("PATCH", 1, HttpStatusCode.ServiceUnavailable)]
    [InlineData("DELETE", 1, HttpStatusCode.ServiceUnavailable)]
    [InlineData("CONNECT", 1, HttpStatusCode.ServiceUnavailable)]
    public async Task KeycloakClient_RetriesOnlySafeMethods(string method, int attempts, HttpStatusCode status)
    {
        var handler = new FailOnceHandler();
        using var factory = new TestApplicationFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddHttpClient("keycloak").ConfigurePrimaryHttpMessageHandler(() => handler)));
        using var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient("keycloak");
        using var request = new HttpRequestMessage(new HttpMethod(method), "http://example.invalid/");
        using var response = await client.SendAsync(request);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(attempts, handler.Attempts);
    }

    [Fact]
    public async Task KeycloakClient_DoesNotRetryPostOnConnectionFailure()
    {
        var handler = new FailOnceHandler { ThrowOnFirstAttempt = true };
        using var factory = new TestApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.SuppressConsoleExceptions((_, exception) =>
                exception is HttpRequestException { Message: "Simulated connection failure." });
            builder.ConfigureServices(services =>
                services.AddHttpClient("keycloak").ConfigurePrimaryHttpMessageHandler(() => handler));
        });
        using var client = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient("keycloak");
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://example.invalid/");

        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request));
        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public void ExpectedExceptionConsoleFilter_ForwardsUnexpectedEvents()
    {
        var recorded = new RecordingLogger();
        var logger = new ExpectedExceptionConsoleFilter.FilteredLogger(recorded, "test",
            (category, exception) => category == "test" && exception.Message == "expected");

        logger.LogError(new InvalidOperationException("expected"), "expected event");
        logger.LogError(new InvalidOperationException("unexpected"), "unexpected event");
        logger.LogInformation("normal event");

        Assert.Equal(["unexpected event", "normal event"], recorded.Messages);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class FailOnceHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public bool ThrowOnFirstAttempt { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++Attempts == 1)
            {
                if (ThrowOnFirstAttempt) throw new HttpRequestException("Simulated connection failure.");
                var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(response);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
