using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Platform.Tests.Shared;

public sealed class TestHostBuilder
{
    private readonly List<Action<IConfigurationBuilder>> _configuration = [];
    private readonly List<Action<IServiceCollection>> _services = [];
    private readonly List<Action<ILoggingBuilder>> _logging = [];

    public string EnvironmentName { get; private set; } = "Development";

    public void UseEnvironment(string environmentName) => EnvironmentName = environmentName;
    public void ConfigureAppConfiguration(Action<object?, IConfigurationBuilder> configure) =>
        _configuration.Add(configuration => configure(null, configuration));
    public void ConfigureServices(Action<IServiceCollection> configure) => _services.Add(configure);
    public void ConfigureLogging(Action<ILoggingBuilder> configure) => _logging.Add(configure);

    internal void ConfigureBuilder(WebApplicationBuilder builder)
    {
        foreach (var configure in _configuration) configure(builder.Configuration);
        foreach (var configure in _logging) configure(builder.Logging);
    }

    internal void ConfigureServices(IServiceCollection services)
    {
        foreach (var configure in _services) configure(services);
    }

    internal TestHostBuilder Clone()
    {
        var result = new TestHostBuilder { EnvironmentName = EnvironmentName };
        result._configuration.AddRange(_configuration);
        result._services.AddRange(_services);
        result._logging.AddRange(_logging);
        return result;
    }
}

public sealed class TestClientOptions
{
    public bool AllowAutoRedirect { get; init; } = true;
}

public sealed class TestApplicationFactory : IDisposable, IAsyncDisposable
{
    private readonly TestHostBuilder _builder;
    private WebApplication? _application;
    private Uri? _address;

    public TestApplicationFactory() : this(new TestHostBuilder()) { }
    private TestApplicationFactory(TestHostBuilder builder) => _builder = builder;

    public IServiceProvider Services => GetApplication().Services;

    public TestApplicationFactory WithWebHostBuilder(Action<TestHostBuilder> configure)
    {
        var builder = _builder.Clone();
        configure(builder);
        return new TestApplicationFactory(builder);
    }

    public HttpClient CreateClient(TestClientOptions? options = null)
    {
        GetApplication();
        return new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = options?.AllowAutoRedirect ?? true,
            UseCookies = true,
            CookieContainer = new CookieContainer()
        }) { BaseAddress = _address };
    }

    private WebApplication GetApplication()
    {
        if (_application is not null) return _application;
        var application = Program.CreateApplication([], _builder.EnvironmentName, _builder.ConfigureBuilder, _builder.ConfigureServices);
        application.Urls.Add("http://127.0.0.1:0");
        try
        {
            application.StartAsync().GetAwaiter().GetResult();
            var addresses = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
                ?? throw new InvalidOperationException("The test server did not expose its listening address.");
            _address = new UriBuilder(addresses.Addresses.Single()) { Host = "localhost" }.Uri;
            _application = application;
            return application;
        }
        catch
        {
            application.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_application is not null)
            await _application.DisposeAsync();
    }
}
