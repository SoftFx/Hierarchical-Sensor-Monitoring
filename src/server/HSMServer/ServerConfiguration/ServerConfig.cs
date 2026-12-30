using HSMCommon;
using HSMServer.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;
using NLog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HSMServer.ServerConfiguration
{
    public class ServerConfig : IServerConfig
    {
        private static readonly JsonSerializerOptions _options = new()
        {
            WriteIndented = true,
        };

        private readonly string _settingsPath = Path.Combine(ConfigPath, ConfigName);

        private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

        private static readonly JsonDocumentOptions _settingsReadOptions = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private readonly object _resaveLock = new();

        private readonly IConfigurationRoot _configuration;


#if RELEASE
        public const string ConfigName = "appsettings.json";
#else
        public const string ConfigName = "appsettings.Development.json";
#endif

        [JsonIgnore]
        public static string ConfigPath { get; } = Path.Combine(Environment.CurrentDirectory, "Config");

        [JsonIgnore]
        public static string ExecutableDirectory { get; }


        [JsonIgnore]
        public static string Version { get; }

        [JsonIgnore]
        public static string Name { get; }

        [JsonIgnore]
        public static string Company { get; }


        public ServerCertificateConfig ServerCertificate { get; }

        public BackupDatabaseConfig BackupDatabase { get; }

        public TelegramConfig Telegram { get; }

        public KestrelConfig Kestrel { get; }

        [JsonIgnore]
        public string TrustedProxiesIgnoredInSettingsFile { get; }

        // The pre-#1590 Kestrel.SensorPort/SitePort keys the settings file still holds. They no
        // longer configure anything (the single Port replaced them), so they are ignored and
        // reported once at startup — Program logs the warning; the resave below drops them.
        [JsonIgnore]
        public string LegacyKestrelPortKeysIgnored { get; }

        // The settings file held the pre-rename kill switch "ApiTokens.Enabled": false and
        // no "Disabled" key. It is ignored (it was also the old persisted default, the two
        // cannot be told apart), so tokens are ON after the upgrade — Program logs a warning.
        [JsonIgnore]
        public bool LegacyApiTokensKillSwitchIgnored { get; }

        public MonitoringOptions MonitoringOptions { get; }

        public AgentConfig Agent { get; }

        public ApiTokensConfig ApiTokens { get; }

        public CollectorSessionsConfig CollectorSessions { get; }

        public HistorySealingConfig HistorySealing { get; }

        public HistoryCompactionConfig HistoryCompaction { get; }

        public TableSensorsConfig TableSensors { get; }

        public LargeFileArchivesConfig LargeFileArchives { get; }
        public LargeFilesConfig LargeFiles { get; }

        public OidcConfig Oidc { get; }

        // HSM's own log files (nlog.config): how long their archives are kept. The environment variable wins over the
        // file (LogsConfig.Bind); applied to every NLog file target at startup (Logging.LogArchiveRetention).
        public LogsConfig Logs { get; }

        // Where the "Open logs" links open the bundled store's web UI (#2034): an origin, or empty for HSM's own.
        public LogsUiConfig LogsUi { get; }

        // A client secret found in the settings file (#1782): ignored, dropped by the resave,
        // reported once at startup without its value.
        [JsonIgnore]
        public bool OidcClientSecretIgnoredInSettingsFile { get; }

        // Why the Oidc section is not used (empty when it is off and well-formed, or complete).
        [JsonIgnore]
        public IReadOnlyList<string> OidcErrors { get; }

        // Where product logs are stored (#2036). Off without the section; a section with errors keeps logs off and is
        // reported at startup (LogStoreConfig.Errors), never stopping the server.
        [JsonIgnore]
        public LogStoreConfig LogStore { get; }

        // What the resave writes for the section: the bound settings, or the section as the file held it when it could
        // not be bound, so a typo is not replaced by the defaults.
        [JsonPropertyName(LogStoreConfig.SectionName)]
        public object LogStoreSection => (object)LogStore.UnboundSection ?? LogStore;


        static ServerConfig()
        {
            var assembly = Assembly.GetExecutingAssembly().GetName();

            Name = assembly.Name;
            ExecutableDirectory = Path.GetDirectoryName(Assembly.GetEntryAssembly().Location);

            Version = assembly.GetVersion().RemoveTailZeroes();
            Company = GetCompany();
            if (!Directory.Exists(ConfigPath))
                FileManager.SafeCreateDirectory(ConfigPath);
        }


        private static string GetCompany()
        {
            return Assembly.GetEntryAssembly()
                ?.GetCustomAttribute<AssemblyCompanyAttribute>()
                ?.Company ?? "Unknown";
        }


        public ServerConfig(IConfigurationRoot configuration)
        {
            _configuration = configuration;

            ServerCertificate = Register<ServerCertificateConfig>(nameof(ServerCertificate));
            BackupDatabase = Register<BackupDatabaseConfig>(nameof(BackupDatabase));
            Telegram = Register<TelegramConfig>(nameof(Telegram));
            Kestrel = Register<KestrelConfig>(nameof(Kestrel));
            MonitoringOptions = Register<MonitoringOptions>(nameof(MonitoringOptions));
            Agent = Register<AgentConfig>(nameof(Agent));
            ApiTokens = Register<ApiTokensConfig>(nameof(ApiTokens));
            CollectorSessions = Register<CollectorSessionsConfig>(nameof(CollectorSessions));
            HistorySealing = Register<HistorySealingConfig>(nameof(HistorySealing));
            HistoryCompaction = Register<HistoryCompactionConfig>(nameof(HistoryCompaction));
            LogsUi = Register<LogsUiConfig>(nameof(LogsUi));
            TableSensors = Register<TableSensorsConfig>(nameof(TableSensors));
            LargeFileArchives = Register<LargeFileArchivesConfig>(nameof(LargeFileArchives));
            LargeFiles = Register<LargeFilesConfig>(nameof(LargeFiles));
            Oidc = OidcConfig.Bind(configuration.GetSection(OidcConfig.SectionName));
            Logs = LogsConfig.Bind(configuration, new ConfigurationBuilder().AddEnvironmentVariables().Build());

            // Deployment-owned, environment only (#1427): a copy in the settings file is ignored.
            Kestrel.TrustedProxies = KestrelConfig.ReadTrustedProxies(new ConfigurationBuilder().AddEnvironmentVariables().Build());
            TrustedProxiesIgnoredInSettingsFile = KestrelConfig.FindTrustedProxiesInSettingsFile(configuration);
            LegacyKestrelPortKeysIgnored = KestrelConfig.FindLegacyPortKeysInSettingsFile(configuration);

            // The OIDC client secret is environment only (#1782), like TrustedProxies.
            Oidc.ClientSecret = OidcConfig.ReadClientSecret(new ConfigurationBuilder().AddEnvironmentVariables().Build());
            OidcClientSecretIgnoredInSettingsFile = OidcConfig.HasClientSecretInSettingsFile(configuration);

            var apiTokensSection = configuration.GetSection(nameof(ApiTokens));
            LegacyApiTokensKillSwitchIgnored = apiTokensSection["Enabled"] is { } legacy
                && string.Equals(legacy.Trim(), "false", StringComparison.OrdinalIgnoreCase)
                && apiTokensSection[nameof(ApiTokensConfig.Disabled)] is null;

            // Startup validation with actionable errors (initiative, section
            // "Configuration"). Throws before the server starts serving.
            ApiTokens.Validate();
            Kestrel.Validate();
            CollectorSessions.Validate();
            HistorySealing.Validate();
            HistoryCompaction.Validate();
            TableSensors.Validate();
            LargeFileArchives.Validate();
            LargeFiles.Validate();
            OidcErrors = Oidc.Validate();

            LogStore = LogStoreConfig.Bind(configuration.GetSection(LogStoreConfig.SectionName));
            LogStore.Resolve(Environment.GetEnvironmentVariable(LogStoreConfig.DomainVariable), Environment.GetEnvironmentVariable);

            ResaveSettings();

            // The API-token kill switch is config-file only (no UI toggle). Follow hand
            // edits of the running file so it applies without a restart — and so a later
            // ResaveSettings (any settings save) cannot write the stale value back.
            ChangeToken.OnChange(_configuration.GetReloadToken, SyncApiTokensKillSwitch);
        }

        private void SyncApiTokensKillSwitch()
        {
            try
            {
                // No section at all means the file is missing or empty mid-save (editors
                // and config tools delete+rename): keep the current state rather than
                // failing open, which a settings save in that window would persist.
                var section = _configuration.GetSection(nameof(ApiTokens));
                if (!section.Exists())
                    return;

                SetApiTokensKillSwitch(section.GetValue<bool?>(nameof(ApiTokensConfig.Disabled)) ?? false, "configuration reload");
            }
            catch (InvalidOperationException)
            {
                // A malformed value in a half-written file: keep the current state; the
                // next change notification re-reads it.
            }
        }

        // The file watcher can miss a hand edit (bind mounts, Docker Desktop, network
        // file systems). Before overwriting the file, adopt the kill switch it holds so a
        // settings save can never silently revert an emergency edit. Absent or malformed
        // values keep the current state, as on reload.
        private void SyncApiTokensKillSwitchFromFile()
        {
            try
            {
                if (!File.Exists(_settingsPath))
                    return;

                // Same leniency as the JSON configuration provider: comments and trailing
                // commas are accepted, keys are case-insensitive.
                using var document = JsonDocument.Parse(File.ReadAllText(_settingsPath), _settingsReadOptions);

                if (TryGetPropertyIgnoreCase(document.RootElement, nameof(ApiTokens), out var section)
                    && TryGetPropertyIgnoreCase(section, nameof(ApiTokensConfig.Disabled), out var disabled))
                {
                    // The configuration binder also accepts "true"/"false" strings.
                    bool? value = disabled.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.String when bool.TryParse(disabled.GetString()?.Trim(), out var parsed) => parsed,
                        _ => null,
                    };

                    if (value is { } known)
                        SetApiTokensKillSwitch(known, "settings file before save");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.Warn($"Could not read ApiTokens.Disabled from {ConfigName} before saving; the in-memory value " +
                             $"(API tokens {(ApiTokens.Disabled ? "OFF" : "ON")}) is written: {ex.Message}");
            }
        }

        // Last match wins on a case-variant duplicate (the configuration provider rejects
        // duplicates outright; this read must not throw, so it takes the latest edit).
        private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
        {
            var found = false;
            value = default;

            if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject())
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        found = true;
                    }

            return found;
        }

        private void SetApiTokensKillSwitch(bool disabled, string source)
        {
            if (ApiTokens.Disabled == disabled)
                return;

            ApiTokens.Disabled = disabled;
            _logger.Warn($"ApiTokens.Disabled changed to {disabled} ({source}): API tokens are now {(disabled ? "OFF" : "ON")}.");
        }

        public void ResaveSettings()
        {
            lock (_resaveLock)
            {
                SyncApiTokensKillSwitchFromFile();
                File.WriteAllText(_settingsPath, JsonSerializer.Serialize(this, _options));
            }
        }


        private T Register<T>(string sectionName) where T : class, new()
        {
            return _configuration.GetSection(sectionName).Get<T>() ?? new T();
        }
    }
}