using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

using Platform.Tests.Shared;

namespace Platform.Tests.Integration;

internal static class ExpectedExceptionConsoleFilter
{
    public static void SuppressConsoleExceptions(this TestHostBuilder builder, Func<string, Exception, bool> isExpected)
    {
        builder.ConfigureServices(services =>
        {
            var console = services.Single(descriptor =>
                descriptor.ServiceType == typeof(ILoggerProvider) &&
                descriptor.ImplementationType == typeof(ConsoleLoggerProvider));
            services.Remove(console);
            services.AddSingleton<ILoggerProvider>(sp => new FilteredConsoleProvider(
                new ConsoleLoggerProvider(
                    sp.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>(),
                    sp.GetServices<ConsoleFormatter>()),
                isExpected));
        });
    }

    internal sealed class FilteredLogger(ILogger inner, string category, Func<string, Exception, bool> isExpected) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is null || !isExpected(category, exception))
                inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    private sealed class FilteredConsoleProvider(
        ConsoleLoggerProvider inner, Func<string, Exception, bool> isExpected) : ILoggerProvider, ISupportExternalScope
    {
        public ILogger CreateLogger(string categoryName) => new FilteredLogger(inner.CreateLogger(categoryName), categoryName, isExpected);
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => inner.SetScopeProvider(scopeProvider);
        public void Dispose() => inner.Dispose();
    }
}
