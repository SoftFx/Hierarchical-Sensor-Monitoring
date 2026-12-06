using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HSMServer.Mcp
{
    /// <summary>
    /// The MCP SDK's logs never go below Information (#2043). The SDK writes whole JSON-RPC messages (tool arguments and
    /// results: a rules preview's lines among them) through its "...Sensitive" log variants whenever its logger is enabled
    /// at Trace. A logging filter would not hold: a more specific category or a provider's own level in configuration
    /// (appsettings.json, an environment variable) overrides it. So the application's <see cref="ILoggerFactory"/> is
    /// wrapped: a logger of an SDK category answers that it is not enabled below Information and drops what is written
    /// there, whatever the filters say. The loggers of every other category are the factory's own.
    /// </summary>
    internal static class McpLogFloor
    {
        public const LogLevel Floor = LogLevel.Information;

        private const string InnerKey = "HSMServer.Mcp.McpLogFloor.Inner";


        public static IServiceCollection AddMcpLogFloor(this IServiceCollection services, string category)
        {
            // The host's factory when a host registered one, LoggerFactory otherwise.
            services.AddLogging();

            if (services.Any(d => d.IsKeyedService && Equals(d.ServiceKey, InnerKey)))
                return services;

            var original = services.Last(d => d.ServiceType == typeof(ILoggerFactory) && !d.IsKeyedService);

            services.Remove(original);
            services.Add(Keyed(original));
            services.AddSingleton<ILoggerFactory>(sp => new Factory(sp.GetRequiredKeyedService<ILoggerFactory>(InnerKey), category));

            return services;
        }

        public static bool IsFloored(string loggerCategory, string category) =>
            loggerCategory is not null && loggerCategory.StartsWith(category, StringComparison.Ordinal) &&
            (loggerCategory.Length == category.Length || loggerCategory[category.Length] == '.');


        // The original registration under a private key: the container builds and disposes it as before.
        private static ServiceDescriptor Keyed(ServiceDescriptor original) =>
            original.ImplementationInstance is { } instance ? new ServiceDescriptor(typeof(ILoggerFactory), InnerKey, instance)
            : original.ImplementationFactory is { } factory ? new ServiceDescriptor(typeof(ILoggerFactory), InnerKey, (sp, _) => factory(sp), original.Lifetime)
            : new ServiceDescriptor(typeof(ILoggerFactory), InnerKey, original.ImplementationType, original.Lifetime);


        private sealed class Factory(ILoggerFactory inner, string category) : ILoggerFactory
        {
            public ILogger CreateLogger(string categoryName)
            {
                var logger = inner.CreateLogger(categoryName);

                return IsFloored(categoryName, category) ? new Floored(logger) : logger;
            }

            public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

            // The inner factory is the container's: it disposes it.
            public void Dispose() { }
        }


        private sealed class Floored(ILogger inner) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => logLevel >= Floor && inner.IsEnabled(logLevel);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (logLevel >= Floor)
                    inner.Log(logLevel, eventId, state, exception, formatter);
            }
        }
    }
}
