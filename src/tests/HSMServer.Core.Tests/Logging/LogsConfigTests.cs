using HSMServer.ServerConfiguration;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Xunit;

namespace HSMServer.Core.Tests.Logging
{
    // Logs:RetentionDays, the age limit of HSM's own log archives: 7 by default, 0 for no limit by days; the environment
    // variable Logs__RetentionDays wins over the settings file, and the resave keeps the file's own value. A negative
    // value or one that is not a whole number stops the server at startup, like the other settings.
    public class LogsConfigTests
    {
        [Fact]
        public void Default_IsSevenDays()
        {
            var config = Bind("{}");

            Assert.Equal(7, config.RetentionDays);
            Assert.Equal(7, config.EffectiveRetentionDays);
        }

        [Theory]
        [InlineData("30", 30)]
        [InlineData("0", 0)]
        [InlineData(" 14 ", 14)]
        public void FileValue_IsUsed(string value, int expected)
        {
            var config = Bind($"{{ \"Logs\": {{ \"RetentionDays\": \"{value}\" }} }}");

            Assert.Equal(expected, config.RetentionDays);
            Assert.Equal(expected, config.EffectiveRetentionDays);
        }

        [Fact]
        public void EnvironmentValue_WinsOverTheFile_AndIsNotPersisted()
        {
            var config = Bind("{ \"Logs\": { \"RetentionDays\": 30 } }", environmentValue: "3");

            Assert.Equal(3, config.EffectiveRetentionDays);
            Assert.Contains(LogsConfig.RetentionDaysVariable, config.EffectiveRetentionSource);

            // The resave writes the file's own value: removing the variable later brings the file's value back.
            var persisted = JsonSerializer.SerializeToElement(config);
            Assert.Equal(30, persisted.GetProperty(nameof(LogsConfig.RetentionDays)).GetInt32());
            Assert.Single(persisted.EnumerateObject());
        }

        [Fact]
        public void EnvironmentValue_WithoutAFileValue_KeepsTheDefaultInTheFile()
        {
            var config = Bind("{}", environmentValue: "0");

            Assert.Equal(0, config.EffectiveRetentionDays);
            Assert.Equal(LogsConfig.DefaultRetentionDays, config.RetentionDays);
        }

        [Fact]
        public void BlankEnvironmentValue_IsUnset()
        {
            var config = Bind("{ \"Logs\": { \"RetentionDays\": 30 } }", environmentValue: " ");

            Assert.Equal(30, config.EffectiveRetentionDays);
        }

        [Theory]
        [InlineData("-1")]
        [InlineData("seven")]
        [InlineData("7.5")]
        [InlineData("99999999999")]
        public void InvalidFileValue_StopsTheStart_NamingTheKey(string value)
        {
            var error = Assert.Throws<InvalidOperationException>(() => Bind($"{{ \"Logs\": {{ \"RetentionDays\": \"{value}\" }} }}"));

            Assert.Contains("Logs.RetentionDays", error.Message);
            Assert.Contains(value, error.Message);
        }

        [Theory]
        [InlineData("-7")]
        [InlineData("7d")]
        public void InvalidEnvironmentValue_StopsTheStart_NamingTheVariable(string value)
        {
            var error = Assert.Throws<InvalidOperationException>(() => Bind("{}", environmentValue: value));

            Assert.Contains("Logs__RetentionDays", error.Message);
            Assert.Contains(value, error.Message);
        }

        [Fact]
        public void ValueFromANonFileProvider_IsNotTakenForTheFileValue()
        {
            // The merged configuration also holds the environment provider; only settings files count as the file value.
            var merged = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { [LogsConfig.RetentionDaysKey] = "30" })
                .Build();

            var config = LogsConfig.Bind(merged, new ConfigurationBuilder().Build());

            Assert.Equal(LogsConfig.DefaultRetentionDays, config.RetentionDays);
            Assert.Equal(LogsConfig.DefaultRetentionDays, config.EffectiveRetentionDays);
        }


        private static LogsConfig Bind(string fileJson, string environmentValue = null)
        {
            var environment = new ConfigurationBuilder()
                .AddInMemoryCollection(environmentValue is null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string> { [LogsConfig.RetentionDaysKey] = environmentValue })
                .Build();

            return LogsConfig.Bind(BuildFromFile(fileJson), environment);
        }

        private static IConfigurationRoot BuildFromFile(string json)
        {
            var directory = Path.Combine(Path.GetTempPath(), "hsm-logs-config-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);

            try
            {
                File.WriteAllText(Path.Combine(directory, "appsettings.json"), json);

                return new ConfigurationBuilder().SetBasePath(directory).AddJsonFile("appsettings.json").Build();
            }
            finally
            {
                // The JSON provider has read the file during Build.
                Directory.Delete(directory, true);
            }
        }
    }
}
