using HSMServer.Core.LogStore;
using HSMServer.ServerConfiguration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NLog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.LogStore
{
    // The server side of the store connection at startup (#2036): report the setting, create the bundled store's write
    // logins, register the read client.
    public static partial class LogStoreStartup
    {
        public static string SecretsFolder => Path.Combine(ServerConfig.ConfigPath, LogStoreConfig.SecretsFolderName);


        public static void Prepare(IServerConfig config, Logger logger)
        {
            var store = config.LogStore;

            if (store is null)
                return;

            if (store.Errors.Count > 0)
            {
                logger.Error($"Product logs are OFF, the {LogStoreConfig.SectionName} section has errors: {string.Join(" ", store.Errors)}");
                return;
            }

            var options = store.Options;

            foreach (var warning in store.Warnings)
                logger.Warn($"Product logs: {warning}");

            if (!options.IsOn)
                return;

            logger.Info($"Product logs: the store is {options}.");

            if (options.Mode != LogStoreMode.Bundled)
                return;

            // HSM's Caddy reads these files when it starts and checks the hosts' writes against them; the agents get
            // them in step 5. A file that exists (written by the operator, or by an earlier start) is kept.
            var secrets = new LogStoreSecretFolder(SecretsFolder);

            foreach (var login in options.Targets.Select(t => t.Write).Where(l => l is not null).Distinct())
            {
                try
                {
                    if (secrets.EnsureGenerated(login.PasswordSecret))
                        logger.Info($"Product logs: created the write login {login} in {SecretsFolder}. Restart Caddy to load a login added " +
                                    "while it runs (docker compose restart caddy).");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.Error($"Product logs: the write login {login} could not be created in {SecretsFolder}: {ex.Message}");
                }
            }

            try
            {
                foreach (var file in FindStaleWriteLogins(SecretsFolder, options))
                    logger.Warn($"Product logs: {file} in {SecretsFolder} is the write login of no configured class and tenant, but HSM's " +
                                "Caddy still accepts writes with it. Delete the file and restart Caddy (docker compose restart caddy) to close it.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Warn($"Product logs: the write logins in {SecretsFolder} could not be listed: {ex.Message}");
            }
        }

        // The files of the form Caddy's entrypoint loads as write logins (logs-<class>-<account>-<project>) that are
        // not the write login of a configured class and tenant: left behind when a tenant or a class was removed from
        // the settings. Sorted; none when the folder does not exist.
        internal static IReadOnlyList<string> FindStaleWriteLogins(string folder, LogStoreOptions options)
        {
            if (!Directory.Exists(folder))
                return [];

            var configured = options.Targets.Select(t => t.Write?.PasswordSecret).Where(n => n is not null).ToHashSet(StringComparer.Ordinal);

            return Directory.EnumerateFiles(folder)
                            .Select(Path.GetFileName)
                            .Where(name => WriteLoginFileRegex().IsMatch(name) && !configured.Contains(name))
                            .Order(StringComparer.Ordinal)
                            .ToList();
        }

        // How long a connection to the store is reused before a new one is opened (and its name resolved again).
        internal static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(5);

        // The read client is captured by singletons (ConfiguredLogStore, the startup check) for the server's lifetime,
        // so IHttpClientFactory never rotates its handler: the handler renews its own connections instead, and a
        // store whose address now resolves elsewhere (a recreated container, a moved DNS name) is found again.
        internal static SocketsHttpHandler CreatePrimaryHandler(LogStoreOptions options)
        {
            var handler = new SocketsHttpHandler { PooledConnectionLifetime = ConnectionLifetime };

            if (options.AllowUntrustedCertificate)
                handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;

            return handler;
        }

        [GeneratedRegex("^logs-[a-z][a-z0-9-]*-[0-9]+-[0-9]+$")]
        private static partial Regex WriteLoginFileRegex();

        public static IServiceCollection AddLogStore(this IServiceCollection services, IServerConfig config)
        {
            var options = config.LogStore?.Options ?? LogStoreOptions.Off;

            services.AddSingleton(options);
            services.AddSingleton<ILogStoreSecrets>(_ => new LogStoreSecretFolder(SecretsFolder));

            // The log catalog (#2042): the addresses readers are given (step 4 replaces them with the read gate's) and the
            // streams found in the store.
            services.AddSingleton<ILogQueryAddresses>(_ => new StoreQueryAddresses(options));
            services.AddSingleton<LogStreamInventory>();

            // Each call has its own timeout (VictoriaLogsClient); the client's own is off.
            services.AddHttpClient<ILogStoreClient, VictoriaLogsClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
                    .ConfigurePrimaryHttpMessageHandler(() => CreatePrimaryHandler(options));

            if (options.IsOn)
            {
                services.AddHostedService<LogStoreStartupCheck>();
                services.AddHostedService<LogStoreSensorsService>();
                services.AddHostedService<LogStreamInventoryService>();
            }

            return services;
        }
    }


    // One look at every class and tenant shortly after the start: reachable with its read login, and what the store
    // dropped so far. A report in the log only; LogStoreSensorsService keeps the diagnostic sensors (#2038).
    internal sealed class LogStoreStartupCheck(LogStoreOptions options, ILogStoreClient client) : BackgroundService
    {
        private static readonly Logger _logger = LogManager.GetLogger("LogStore");


        protected override async Task ExecuteAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);

                foreach (var target in options.Targets)
                {
                    var health = await client.GetHealthAsync(target, token);

                    if (!health.IsOk)
                    {
                        _logger.Warn($"Product logs: {target} is not readable ({health.Status}): {health.Message}");
                        continue;
                    }

                    var drops = await client.GetDropCountersAsync(target, token);

                    _logger.Info(drops.IsOk
                        ? $"Product logs: {target} answers in {health.Value.Latency.TotalMilliseconds:0} ms; lines the store dropped since its start: {drops.Value.Total}."
                        : $"Product logs: {target} answers in {health.Value.Latency.TotalMilliseconds:0} ms; its drop counters are not readable ({drops.Status}): {drops.Message}");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Product logs: the startup check of the store failed.");
            }
        }
    }
}
