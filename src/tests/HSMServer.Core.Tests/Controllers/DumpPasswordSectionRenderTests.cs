using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Core.LargeFiles.DumpPasswords;
using HSMServer.Core.Model;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Model.Authentication;
using HSMServer.Model.LargeFiles;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // The dump password section of a product's settings as the server renders it for a Manager of the root product.
    public sealed class DumpPasswordSectionRenderTests : IAsyncLifetime
    {
        private delegate void OutProductCallback(Guid id, out ProductModel product);

        private readonly FileAccordionsModelHolder _holder = new() { View = "~/Views/Product/_DumpPassword.cshtml" };
        private readonly ProductModel _root = new(EntitiesFactory.BuildProductEntity(name: "root") with { Id = Guid.NewGuid().ToString() });
        private readonly Mock<ITreeValuesCache> _cache = new();
        private readonly Mock<IDumpPasswordService> _passwords = new();
        private readonly Mock<IServerConfig> _config = new();

        private IHost _host;
        private HttpClient _client;


        public async Task InitializeAsync()
        {
            _cache.Setup(c => c.TryGetProduct(_root.Id, out It.Ref<ProductModel>.IsAny))
                .Callback(new OutProductCallback((Guid _, out ProductModel p) => p = _root))
                .Returns(true);

            var version = new DumpPasswordVersion(1, "Current-Dump-Password-0123456789", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), "admin", null);

            _passwords.Setup(p => p.HasPassword(_root.Id)).Returns(true);
            _passwords.Setup(p => p.GetVersions(_root.Id)).Returns(new List<DumpPasswordVersion> { version });
            _passwords.Setup(p => p.GetCurrent(_root.Id)).Returns(version);
            _config.Setup(c => c.LargeFileArchives).Returns(new LargeFileArchivesConfig());

            var manager = new User("managerA") { ProductsRoles = { (_root.Id, ProductRoleEnum.ProductManager) } };

            _host = await Host.CreateDefaultBuilder()
                .UseEnvironment(Environments.Development)
                .ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureWebHost(web =>
                {
                    web.UseTestServer();
                    web.ConfigureServices(services =>
                    {
                        services.AddControllersWithViews()
                                .AddApplicationPart(typeof(HomeController).Assembly)
                                .AddApplicationPart(typeof(FileAccordionsRenderController).Assembly);
                        services.AddSingleton(_holder);
                        services.AddSingleton(new DumpPasswordPageService(_cache.Object, _passwords.Object, _config.Object));
                    });
                    web.Configure(app =>
                    {
                        app.Use((context, next) =>
                        {
                            context.User = manager;
                            return next();
                        });
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapControllers());
                    });
                })
                .StartAsync();

            _client = _host.GetTestClient();
        }

        public async Task DisposeAsync()
        {
            _client?.Dispose();

            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
        }


        // #2031: a maxlength made the browser cut a longer paste silently and the cut value was saved; the server's own
        // check (TooLong, whose message names the limit) has to answer instead.
        [Fact]
        public async Task The_password_input_does_not_cut_a_long_value_and_names_the_limits()
        {
            var input = Regex.Match(await RenderAsync(), "<input[^>]*id=\"dumpPasswordInput\"[^>]*>").Value;

            Assert.NotEmpty(input);
            Assert.DoesNotContain("maxlength", input, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"{DumpPasswordRules.MinTypedLength} to {DumpPasswordRules.MaxLength} printable ASCII characters", input);
            Assert.Contains($"at most {DumpPasswordRules.MaxLength} characters", DumpPasswordPageService.TooLongMessage);
        }


        // #2029: Show toggles to Hide, and Hide clears the values without asking the server again. Only the script's text is
        // checked here: no test of this project runs the page's JavaScript.
        [Fact]
        public async Task The_show_button_toggles_to_hide_and_hide_clears_without_a_request()
        {
            var html = await RenderAsync();

            var script = html[html.IndexOf("const showButton", StringComparison.Ordinal)..];
            var hideBranch = script[script.IndexOf("if (showButton.dataset.shown === 'true')", StringComparison.Ordinal)..];
            hideBranch = hideBranch[..hideBranch.IndexOf("return;", StringComparison.Ordinal)];

            Assert.Contains("Hide'", script);
            Assert.Contains("showButton.dataset.shown = 'true'", script);
            Assert.Contains("target.replaceChildren()", script[..script.IndexOf("if (showButton.dataset.shown === 'true')", StringComparison.Ordinal)]);
            Assert.DoesNotContain("post(", hideBranch);
        }


        private async Task<string> RenderAsync()
        {
            _holder.Model = _root.Id;

            using var response = await _client.GetAsync("/test/render");

            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

            return await response.Content.ReadAsStringAsync();
        }
    }
}
