using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Model.Agent;
using HSMServer.SensorApi;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // #2026 (after #1812): the agent never updates itself, so the server has no switch for it and
    // sends no update directive. The version manifest is the staged version and its SHA-256, what
    // hsm-agent.exe --check-update and --update read; and a settings file that still carries the
    // retired Agent.AutoUpdateEnabled key loads as before.
    public sealed class AgentManualUpdateServerTests : IDisposable
    {
        private readonly string _webRoot = Path.Combine(Path.GetTempPath(), $"hsm-agent-manifest-{Guid.NewGuid():N}");

        public AgentManualUpdateServerTests()
        {
            Directory.CreateDirectory(Path.Combine(_webRoot, "agent"));
            File.WriteAllBytes(Path.Combine(_webRoot, "agent", AgentInstallerBundle.ExeName), [1, 2, 3]);
            File.WriteAllText(Path.Combine(_webRoot, "agent", "version.txt"), "9.9.9");
        }

        public void Dispose() => Directory.Delete(_webRoot, recursive: true);


        [Fact]
        public void VersionManifest_IsTheStagedVersionAndItsHash()
        {
            var config = new Mock<IServerConfig>();
            config.Setup(c => c.Agent).Returns(new AgentConfig());

            var controller = new AgentController(new Mock<IUserManager>().Object, new Mock<ITreeValuesCache>().Object, config.Object, Environment())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };

            var ok = Assert.IsType<OkObjectResult>(controller.GetVersion());
            using var manifest = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));

            var root = manifest.RootElement;
            Assert.Equal("9.9.9", root.GetProperty("version").GetString());
            // The SHA-256 of the three bytes staged above.
            Assert.Equal("039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81", root.GetProperty("sha256").GetString());
            Assert.False(root.TryGetProperty("updateEnabled", out _)); // nothing in the manifest tells an agent to update itself
        }

        // #2117: the manifest names the staged release signature, as base64, for the agent to check
        // before it installs anything — and says there is none, as null, when none is staged.
        [Fact]
        public void VersionManifest_CarriesTheStagedSignature_OrNone()
        {
            var config = new Mock<IServerConfig>();
            config.Setup(c => c.Agent).Returns(new AgentConfig());
            var controller = new AgentController(new Mock<IUserManager>().Object, new Mock<ITreeValuesCache>().Object, config.Object, Environment())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };

            static JsonElement Manifest(AgentController controller) =>
                JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(controller.GetVersion()).Value)).RootElement;

            var none = Manifest(controller);
            Assert.True(none.TryGetProperty("signature", out var absent), "the field is there, for an agent to be told that this server stages none");
            Assert.Equal(JsonValueKind.Null, absent.ValueKind);

            var signature = new byte[] { 1, 2, 3, 4, 250, 251 };
            File.WriteAllBytes(Path.Combine(_webRoot, "agent", AgentInstallerBundle.SignatureName), signature);

            Assert.Equal(Convert.ToBase64String(signature), Manifest(controller).GetProperty("signature").GetString());
        }

        [Fact]
        public void Directives_NeverOfferAnUpdate()
        {
            var directives = new AgentDirectives();

            Assert.DoesNotContain(directives.For("0.6.0", product: null), directive => directive.StartsWith("update-available"));
        }

        [Theory]
        [InlineData("true")]
        [InlineData("false")]
        public void SettingsWithTheRetiredAutoUpdateEnabledKey_StillLoad(string value)
        {
            var json = $$"""{ "Agent": { "ExternalConnectionUrl": "https://hsm.example.com", "AutoUpdateEnabled": {{value}}, "EnableTopCpuProcesses": true } }""";
            var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

            // The same call ServerConfig.Register makes for the section.
            var agent = configuration.GetSection(nameof(IServerConfig.Agent)).Get<AgentConfig>();

            Assert.NotNull(agent);
            Assert.Equal("https://hsm.example.com", agent.ExternalConnectionUrl);
            Assert.True(agent.EnableTopCpuProcesses);
        }


        private IWebHostEnvironment Environment()
        {
            var environment = new Mock<IWebHostEnvironment>();
            environment.Setup(e => e.WebRootPath).Returns(_webRoot);
            return environment.Object;
        }
    }
}
