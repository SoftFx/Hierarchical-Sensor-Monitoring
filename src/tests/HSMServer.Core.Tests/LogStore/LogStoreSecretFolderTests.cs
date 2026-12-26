using HSMServer.Core.LogStore;
using System;
using System.IO;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The folder of the store passwords (#2036): names cannot form a path, trailing whitespace is dropped as Caddy's
    // entrypoint drops it, and a generated password never replaces an existing file.
    public sealed class LogStoreSecretFolderTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsm-log-secrets-{Guid.NewGuid():N}");


        public void Dispose()
        {
            if (Directory.Exists(_folder))
                Directory.Delete(_folder, recursive: true);
        }


        [Theory]
        [InlineData("logs-short-0-0", true)]
        [InlineData("short_read", true)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("..", false)]
        [InlineData("a/b", false)]
        [InlineData("a\\b", false)]
        [InlineData("a.txt", false)]
        [InlineData("a b", false)]
        public void IsValidName(string name, bool valid) => Assert.Equal(valid, LogStoreSecretFolder.IsValidName(name));

        [Fact]
        public void TryRead_DropsTrailingWhitespace()
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "reader"), "  pass word \r\n");

            Assert.True(new LogStoreSecretFolder(_folder).TryRead("reader", out var value));
            Assert.Equal("  pass word", value);
        }

        [Fact]
        public void TryRead_MissingEmptyOrInvalid_IsFalse()
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "empty"), " \n");
            var secrets = new LogStoreSecretFolder(_folder);

            Assert.False(secrets.TryRead("missing", out _));
            Assert.False(secrets.TryRead("empty", out _));
            Assert.False(secrets.TryRead("../empty", out _));
            Assert.False(new LogStoreSecretFolder(Path.Combine(_folder, "absent")).TryRead("empty", out _));
        }

        [Fact]
        public void EnsureGenerated_CreatesTheFolderAndARandomPassword_Once()
        {
            var secrets = new LogStoreSecretFolder(_folder);

            Assert.True(secrets.EnsureGenerated("logs-short-0-0"));
            Assert.True(secrets.TryRead("logs-short-0-0", out var first));
            Assert.Equal(32, first.Length);
            Assert.Matches("^[A-Za-z0-9_-]+$", first);

            Assert.False(secrets.EnsureGenerated("logs-short-0-0"));
            Assert.True(secrets.TryRead("logs-short-0-0", out var again));
            Assert.Equal(first, again);

            Assert.True(secrets.EnsureGenerated("logs-short-7-0"));
            Assert.True(secrets.TryRead("logs-short-7-0", out var other));
            Assert.NotEqual(first, other);
            Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        }

        [Fact]
        public void EnsureGenerated_KeepsTheOperatorsFile()
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "logs-long-0-0"), "chosen-by-the-operator");
            var secrets = new LogStoreSecretFolder(_folder);

            Assert.False(secrets.EnsureGenerated("logs-long-0-0"));
            Assert.True(secrets.TryRead("logs-long-0-0", out var value));
            Assert.Equal("chosen-by-the-operator", value);
        }

        [Fact]
        public void EnsureGenerated_InvalidName_Throws()
        {
            Assert.Throws<ArgumentException>(() => new LogStoreSecretFolder(_folder).EnsureGenerated("../x"));
        }

        [Fact]
        public void EnsureGenerated_OnLinux_IsReadableByTheOwnerOnly()
        {
            if (OperatingSystem.IsWindows())
                return;

            var secrets = new LogStoreSecretFolder(_folder);
            secrets.EnsureGenerated("logs-short-0-0");

            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_folder, "logs-short-0-0")));
        }
    }


    public class LogStoreRetentionTests
    {
        [Theory]
        [InlineData("60d", 60 * 24.0)]
        [InlineData("365d", 365 * 24.0)]
        [InlineData("1y", 365 * 24.0)]
        [InlineData("4w", 28 * 24.0)]
        [InlineData("12h", 12.0)]
        [InlineData("1y6d", 371 * 24.0)]
        [InlineData("1.5d", 36.0)]
        [InlineData(" 2 ", 62 * 24.0)]
        public void TryParse_ReadsWhatVictoriaLogsReads(string text, double hours)
        {
            Assert.True(LogStoreRetention.TryParse(text, out var retention));
            Assert.Equal(TimeSpan.FromHours(hours), retention);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("0d")]
        [InlineData("-1d")]
        [InlineData("60 days")]
        [InlineData("d")]
        [InlineData("1M")]
        [InlineData("99999999999999y")]
        public void TryParse_Refuses(string text) => Assert.False(LogStoreRetention.TryParse(text, out _));
    }
}
