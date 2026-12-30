using Microsoft.Extensions.Configuration;
using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace HSMServer.ServerConfiguration
{
    // HSM's own log files (src/server/HSMServer/nlog.config). Read once at startup: a change takes effect on the next
    // server start. The file names and layout stay as they are, because log shippers read them.
    public sealed class LogsConfig
    {
        public const string SectionName = "Logs";

        public const string RetentionDaysKey = SectionName + ":" + nameof(RetentionDays);

        // The environment variable that sets RetentionDays and wins over the settings file.
        public const string RetentionDaysVariable = SectionName + "__" + nameof(RetentionDays);

        public const int DefaultRetentionDays = 7;


        // How many days the archives under Logs/Archives are kept (the age limit of every file target). 0 means no
        // limit by days; the cap of 60 archives per target stays either way. This is the settings file's own value:
        // the resave writes it back, never the environment's.
        public int RetentionDays { get; set; } = DefaultRetentionDays;

        // What the server uses: the environment variable when it is set, otherwise RetentionDays.
        [JsonIgnore]
        public int EffectiveRetentionDays { get; private set; } = DefaultRetentionDays;

        // Where EffectiveRetentionDays came from, for the startup log line.
        [JsonIgnore]
        public string EffectiveRetentionSource { get; private set; } = "default";


        // Binds the settings file's value and the environment's separately. The settings file is registered after the
        // environment provider and is rewritten on every start, so a value read through the merged configuration would
        // be persisted and then override the environment on the next start; the environment variable must win.
        // Throws for a negative value or one that is not a whole number: the server does not start with it.
        public static LogsConfig Bind(IConfigurationRoot configuration, IConfiguration environment)
        {
            var config = new LogsConfig();

            var fileValue = ReadFromSettingsFiles(configuration);
            if (fileValue is not null)
            {
                config.RetentionDays = Parse(fileValue, $"{SectionName}.{nameof(RetentionDays)} in {ServerConfig.ConfigName}");
                config.EffectiveRetentionSource = ServerConfig.ConfigName;
            }

            config.EffectiveRetentionDays = config.RetentionDays;

            var environmentValue = environment[RetentionDaysKey];
            if (!string.IsNullOrWhiteSpace(environmentValue))
            {
                config.EffectiveRetentionDays = Parse(environmentValue, $"The environment variable {RetentionDaysVariable}");
                config.EffectiveRetentionSource = $"environment variable {RetentionDaysVariable}";
            }

            return config;
        }

        // The last settings file that holds the key wins, as in the merged configuration. A blank value is unset.
        private static string ReadFromSettingsFiles(IConfigurationRoot configuration)
        {
            string value = null;

            foreach (var provider in configuration.Providers.OfType<FileConfigurationProvider>())
                if (provider.TryGet(RetentionDaysKey, out var candidate) && !string.IsNullOrWhiteSpace(candidate))
                    value = candidate;

            return value;
        }

        private static int Parse(string value, string source)
        {
            if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && days >= 0)
                return days;

            throw new InvalidOperationException($"{source} = '{value}' is invalid: use a whole number of days to keep HSM's log archives " +
                                                $"(default {DefaultRetentionDays}), or 0 for no limit by days.");
        }
    }
}
