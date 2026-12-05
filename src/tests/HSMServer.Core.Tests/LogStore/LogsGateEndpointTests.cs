using HSMServer.Authentication;
using HSMServer.BackgroundServices;
using HSMServer.Core.Cache;
using HSMServer.Core.LogStore;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.ProductLogs;
using HSMServer.Folders;
using HSMServer.LogStore;
using HSMServer.Middleware;
using HSMServer.Model.Authentication;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    /// <summary>
    /// The read gate's endpoint (#2039) on a TestServer with the app's own pipeline pieces: the trusted-proxy record and
    /// forwarded headers, the bearer guard, the real cookie and HsmApiToken schemes over the real owner-mirroring evaluator,
    /// usage monitoring, UserProcessorMiddleware and the mapping of LogStoreStartup. Caddy is the client: it calls
    /// <c>GET /logs-gate?class=..</c> from the trusted proxy with the reader's own headers.
    /// </summary>
    public sealed class LogsGateEndpointTests : IDisposable
    {
        private const string ProxyPeer = "10.0.0.1";
        private const string OtherPeer = "10.0.0.99";
        private const string TestPeerHeader = "X-Test-Peer";
        private const string SignInPath = "/test-sign-in";
        private const string LegacyPath = "/Home/Index";

        private static readonly LogTenant T00 = new(0, 0);
        private static readonly LogTenant T70 = new(7, 0);

        private delegate void TryAuthenticateCallback(string presented, out ApiTokenInfo token);

        private readonly Dictionary<string, User> _usersByName = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, User> _usersById = [];
        private readonly Dictionary<string, ApiTokenInfo> _tokensById = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, List<(LogTenant Tenant, string Name)>> _names = [];
        private readonly List<IHost> _hosts = [];
        private char _nextTokenLetter = 'A';

        private readonly Mock<ITreeValuesCache> _cache = new();
        private readonly Mock<IUserManager> _users = new();
        private readonly Mock<IApiTokenManager> _tokens = new();
        private readonly Mock<IApiTokenUsageGate> _usage = new();

        private readonly ProductModel _alpha;
        private readonly ProductModel _beta;
        private readonly User _admin;
        private readonly User _viewerA;
        private readonly User _managerB;
        private readonly User _nobody;


        public LogsGateEndpointTests()
        {
            _alpha = AddProduct("alpha", (T00, "alpha"), (T00, "alpha-old"));
            _beta = AddProduct("beta", (T00, "beta"), (T70, "beta-seven"));

            _admin = AddUser(new User("admin") { IsAdmin = true });
            _viewerA = AddUser(new User("viewerA") { ProductsRoles = { (_alpha.Id, ProductRoleEnum.ProductViewer) } });
            _managerB = AddUser(new User("managerB") { ProductsRoles = { (_beta.Id, ProductRoleEnum.ProductManager) } });
            _nobody = AddUser(new User("nobody"));

            _cache.Setup(c => c.GetProducts()).Returns(() => [_alpha, _beta]);

            _users.Setup(u => u[It.IsAny<string>()]).Returns((string name) => name is null ? null : _usersByName.GetValueOrDefault(name));
            _users.Setup(u => u[It.IsAny<Guid>()]).Returns((Guid id) => _usersById.GetValueOrDefault(id));

            _tokens.Setup(t => t.IsTokenLive(It.IsAny<string>())).Returns((string id) => _tokensById.ContainsKey(id));
            _tokens.Setup(t => t.GetToken(It.IsAny<string>())).Returns((string id) => _tokensById.GetValueOrDefault(id));
            _tokens.Setup(t => t.TryGetEntityId(It.IsAny<string>(), out It.Ref<Guid>.IsAny)).Returns(false);

            _usage.Setup(u => u.Enabled).Returns(true);
        }

        public void Dispose()
        {
            foreach (var host in _hosts)
                host.Dispose();
        }


        // === Who reads ===

        [Fact]
        public async Task ACookieViewer_ReadsItsProductsNames()
        {
            var answer = await GateAsync(await WebClientAsync(_viewerA));

            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Equal("0", Header(answer, LogReadGateService.AccountHeader));
            Assert.Equal("0", Header(answer, LogReadGateService.ProjectHeader));
            Assert.Equal("{product in (\"alpha\",\"alpha-old\")}", Header(answer, LogReadGateService.FilterHeader));
            Assert.Null(Header(answer, LogReadGateService.TenantsHeader));
            Assert.Equal("no-store", answer.Headers.CacheControl?.ToString());
        }

        [Fact]
        public async Task AnAdministrator_ReadsEverything_WithTheExplicitStar()
        {
            var answer = await GateAsync(await WebClientAsync(_admin), tenants: true);

            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Equal("*", Header(answer, LogReadGateService.FilterHeader));
            Assert.Equal("[{\"account_id\":0,\"project_id\":0},{\"account_id\":7,\"project_id\":0},{\"account_id\":9,\"project_id\":3}]", Header(answer, LogReadGateService.TenantsHeader));
        }

        [Fact]
        public async Task AReadWriteToken_ReadsAsItsOwner()
        {
            var answer = await GateAsync(ApiClient(AddToken(_managerB)));

            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Equal("{product in (\"beta\")}", Header(answer, LogReadGateService.FilterHeader));
        }

        [Fact]
        public async Task AReadOnlyToken_Reads()
        {
            var answer = await GateAsync(ApiClient(AddToken(_viewerA, readOnly: true)));

            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Equal("{product in (\"alpha\",\"alpha-old\")}", Header(answer, LogReadGateService.FilterHeader));
        }

        [Fact]
        public async Task AReaderWithNoProducts_IsRefused_403()
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await GateAsync(await WebClientAsync(_nobody))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await GateAsync(ApiClient(AddToken(_nobody)))).StatusCode);
        }

        [Fact]
        public async Task ARoleRemovedBetweenTwoCalls_CountsOnTheSecond()
        {
            var web = await WebClientAsync(_viewerA);
            var api = ApiClient(AddToken(_viewerA));

            Assert.Equal(HttpStatusCode.OK, (await GateAsync(web)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await GateAsync(api)).StatusCode);

            _viewerA.ProductsRoles.Clear();

            Assert.Equal(HttpStatusCode.Forbidden, (await GateAsync(web)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await GateAsync(api)).StatusCode);
        }


        // === Credentials that do not read ===

        [Fact]
        public async Task ARevokedToken_Is401()
        {
            var credential = AddToken(_managerB);
            _tokensById.Clear();

            Assert.Equal(HttpStatusCode.Unauthorized, (await GateAsync(ApiClient(credential))).StatusCode);
        }

        [Theory]
        [InlineData("hsm_pat_garbage")]
        [InlineData("hsm_pat_v1_AAAAAAAAAAAAAAAAAAAAAA.unknownsecretunknownsecretunknownsecretunk")] // well-formed: unknown or expired
        [InlineData("hsm_pat_v2_AAAAAAAAAAAAAAAAAAAAAA.BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB")] // a future family member
        public async Task AMalformedUnknownOrExpiredToken_Is401(string credential)
        {
            var answer = await GateAsync(ApiClient(credential));

            Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
            Assert.Null(Header(answer, LogReadGateService.FilterHeader));
        }

        [Fact]
        public async Task AnAccessKey_IsNoCredential()
        {
            var key = Guid.NewGuid().ToString();

            var asHeader = Client();
            asHeader.DefaultRequestHeaders.Add("Key", key);

            var asBearer = Client();
            asBearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

            Assert.Equal(HttpStatusCode.Unauthorized, (await GateAsync(asHeader)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await GateAsync(asBearer)).StatusCode);
        }

        [Fact]
        public async Task ATokenWinsOverTheCookie()
        {
            var client = await WebClientAsync(_viewerA);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AddToken(_managerB));

            var answer = await GateAsync(client);

            Assert.Equal("{product in (\"beta\")}", Header(answer, LogReadGateService.FilterHeader));
        }

        [Fact]
        public async Task AnInvalidToken_IsNotReplacedByTheCookie()
        {
            var client = await WebClientAsync(_admin);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "hsm_pat_v1_AAAAAAAAAAAAAAAAAAAAAA.revoked");

            var answer = await GateAsync(client);

            Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
            Assert.Null(Header(answer, LogReadGateService.FilterHeader));
        }

        [Fact]
        public async Task Anonymous_PageLoad_IsSentToTheLoginPage_WithTheLocalAddress()
        {
            var html = await GateAsync(Client(), configure: r =>
            {
                r.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
                r.Headers.Add(LogReadGateService.ForwardedUriHeader, "/logs/short/select/vmui/?a=1");
            });

            var navigate = await GateAsync(Client(), configure: r => r.Headers.Add("Sec-Fetch-Mode", "navigate"));

            Assert.Equal(HttpStatusCode.Redirect, html.StatusCode);
            Assert.Equal("/Account/Index?ReturnUrl=%2Flogs%2Fshort%2Fselect%2Fvmui%2F%3Fa%3D1", html.Headers.Location?.OriginalString);
            Assert.Equal(HttpStatusCode.Redirect, navigate.StatusCode);
            Assert.Equal("/Account/Index", navigate.Headers.Location?.OriginalString);
        }

        [Theory]
        [InlineData("//evil.example/x")]
        [InlineData("/\\evil.example")]
        [InlineData("https://evil.example/")]
        public async Task Anonymous_PageLoad_NeverRedirectsOffSite(string forwardedUri)
        {
            var answer = await GateAsync(Client(), configure: r =>
            {
                r.Headers.Accept.ParseAdd("text/html");
                r.Headers.Add(LogReadGateService.ForwardedUriHeader, forwardedUri);
            });

            Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
            Assert.Equal("/Account/Index", answer.Headers.Location?.OriginalString);
        }

        [Fact]
        public async Task Anonymous_FetchOrScript_Is401()
        {
            var answer = await GateAsync(Client(), configure: r => r.Headers.Accept.ParseAdd("application/json"));

            Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
            Assert.Null(answer.Headers.Location);
        }


        // === Where the gate exists ===

        [Fact]
        public async Task APeerThatIsNotTheTrustedProxy_Gets404()
        {
            var answer = await GateAsync(await WebClientAsync(_admin), peer: OtherPeer);

            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.Null(Header(answer, LogReadGateService.FilterHeader));
        }

        [Fact]
        public async Task WithoutATrustedProxy_EveryRequestGets404()
        {
            var host = BuildHost(LogReadGateTests.Bundled(), trustProxy: false);

            Assert.Equal(HttpStatusCode.NotFound, (await GateAsync(await WebClientAsync(_admin, host))).StatusCode);
        }

        [Fact]
        public async Task AnExistingStoreOrNoStore_HasNoGate()
        {
            var existing = LogCatalogBuilderTests.StandardStore();

            foreach (var options in new[] { existing, LogStoreOptions.Off })
            {
                var host = BuildHost(options);

                Assert.Equal(HttpStatusCode.NotFound, (await GateAsync(await WebClientAsync(_admin, host))).StatusCode);
            }
        }

        [Theory]
        [InlineData("medium")]
        [InlineData("")]
        [InlineData("short&class=long")]
        [InlineData(null)]
        public async Task AnUnknownOrAmbiguousClass_Gets404(string className)
        {
            var path = className is null ? LogReadGateService.EndpointPath : $"{LogReadGateService.EndpointPath}?class={className}";

            var answer = await SendAsync(await WebClientAsync(_admin), path);

            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
        }


        // === What the client sends ===

        [Fact]
        public async Task ClientSentGateHeaders_AreIgnored()
        {
            var answer = await GateAsync(await WebClientAsync(_viewerA), configure: r =>
            {
                r.Headers.Add(LogReadGateService.FilterHeader, "*");
                r.Headers.Add(LogReadGateService.AccountHeader, "7");
                r.Headers.Add(LogReadGateService.ProjectHeader, "0");
            });

            Assert.Equal("{product in (\"alpha\",\"alpha-old\")}", Header(answer, LogReadGateService.FilterHeader));
            Assert.Equal("0", Header(answer, LogReadGateService.AccountHeader));
        }

        [Fact]
        public async Task ARequestedTenant_IsTaken_OnlyWhereTheReaderHasNames()
        {
            var options = TwoTenants();
            var host = BuildHost(options);
            var managerB = ApiClient(AddToken(_managerB), host);
            var viewerA = await WebClientAsync(_viewerA, host);

            var seven = await GateAsync(managerB, tenants: true, configure: r => { r.Headers.Add("AccountID", "7"); r.Headers.Add("ProjectID", "0"); });
            var refused = await GateAsync(viewerA, tenants: true, configure: r => r.Headers.Add("AccountID", "7"));

            Assert.Equal("7", Header(seven, LogReadGateService.AccountHeader));
            Assert.Equal("{product in (\"beta-seven\")}", Header(seven, LogReadGateService.FilterHeader));
            Assert.Equal("[{\"account_id\":0,\"project_id\":0},{\"account_id\":7,\"project_id\":0}]", Header(seven, LogReadGateService.TenantsHeader));

            Assert.Equal("0", Header(refused, LogReadGateService.AccountHeader));
            Assert.Equal("{product in (\"alpha\",\"alpha-old\")}", Header(refused, LogReadGateService.FilterHeader));
            Assert.Equal("[{\"account_id\":0,\"project_id\":0}]", Header(refused, LogReadGateService.TenantsHeader));
        }


        // === The rest of the pipeline ===

        [Fact]
        public async Task AnHsmToken_IsStillRefused_OnOtherLegacyRoutes()
        {
            var api = ApiClient(AddToken(_admin));

            var legacy = await SendAsync(api, LegacyPath);
            var lookalike = await SendAsync(api, LogReadGateService.EndpointPath + "/x?class=short");

            Assert.Equal(HttpStatusCode.Unauthorized, legacy.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, lookalike.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await GateAsync(api)).StatusCode);
        }

        [Fact]
        public async Task ATokenRead_IsCountedAsARestRequestOfTheToken()
        {
            var credential = AddToken(_managerB);
            var entityId = _tokensById.Values.Single().EntityId;
            _tokens.Setup(t => t.TryGetEntityId(It.IsAny<string>(), out entityId)).Returns(true);

            Assert.Equal(HttpStatusCode.OK, (await GateAsync(ApiClient(credential))).StatusCode);

            _usage.Verify(u => u.AddRestRequest("managerB", entityId, It.IsAny<double>()), Times.Once);
        }


        // === The world ===

        private static LogStoreOptions TwoTenants()
        {
            var bundled = LogReadGateTests.Bundled();

            return new LogStoreOptions { Mode = LogStoreMode.Bundled, Targets = [.. bundled.Targets.Where(t => t.ClassName == "short" && t.AccountId != 9)] };
        }

        private ProductModel AddProduct(string name, params (LogTenant Tenant, string Name)[] names)
        {
            var product = new ProductModel(EntitiesFactory.BuildProductEntity(name: name) with { Id = Guid.NewGuid().ToString() });

            _names[product.Id] = [.. names];
            return product;
        }

        private User AddUser(User user)
        {
            _usersByName[user.Name] = user;
            _usersById[user.Id] = user;
            return user;
        }

        private string AddToken(User owner, bool readOnly = false)
        {
            var tokenId = new string(_nextTokenLetter++, 22);
            var credential = ApiTokenMaterial.FormatToken(tokenId, new string('B', 43));
            var token = new ApiTokenInfo { EntityId = Guid.NewGuid(), OwnerUserId = owner.Id, Name = $"token of {owner.Name}", ReadOnly = readOnly };

            _tokensById[tokenId] = token;

            _tokens.Setup(m => m.TryAuthenticate(credential, out It.Ref<ApiTokenInfo>.IsAny))
                .Callback(new TryAuthenticateCallback((string _, out ApiTokenInfo info) => info = token))
                .Returns(true);

            return credential;
        }

        private IHost _defaultHost;

        private IHost DefaultHost => _defaultHost ??= BuildHost(LogReadGateTests.Bundled());

        private IHost BuildHost(LogStoreOptions options, bool trustProxy = true)
        {
            var names = new Mock<ILogReadableNames>();
            names.Setup(n => n.GetReadableNames(It.IsAny<IEnumerable<Guid>>())).Returns((IEnumerable<Guid> ids) =>
                ids.SelectMany(id => _names.GetValueOrDefault(id) ?? [])
                   .GroupBy(n => n.Tenant)
                   .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(n => n.Name).Distinct().Order(StringComparer.Ordinal)]));

            ForwardedHeadersOptions forwarding = trustProxy ? TrustedProxyOptionsFactory.Build([ProxyPeer]) : null;

            var host = Host.CreateDefaultBuilder()
                .UseEnvironment(Environments.Development)
                .ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureWebHost(web =>
                {
                    web.UseTestServer();
                    web.ConfigureServices(services =>
                    {
                        services.AddRouting();

                        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                            .AddCookie(o => o.LoginPath = new PathString("/Account/Index"))
                            .AddHsmApiTokenScheme();
                        services.AddHsmApiTokenAuthorization();

                        services.AddSingleton(_cache.Object);
                        services.AddSingleton(_users.Object);
                        services.AddSingleton(_tokens.Object);
                        services.AddSingleton(new Mock<IFolderManager>().Object);
                        services.AddSingleton(new Mock<IApiTokenSecurityEventSink>().Object);
                        services.AddSingleton(_usage.Object);
                        services.AddSingleton<IApiTokenAuthorizationService, ApiTokenAuthorizationService>();
                        services.AddSingleton(new ApiTokensConfig { Enabled = true });
                        services.AddSingleton<ApiTokenInvalidAttemptLimiter>();
                        services.AddSingleton(names.Object);

                        // The registration of LogStoreStartup.AddLogStore for this setting.
                        services.AddSingleton(options);

                        if (options.Mode == LogStoreMode.Bundled)
                            services.AddSingleton<LogReadGateService>();
                    });
                    web.Configure(app =>
                    {
                        app.Use((context, next) =>
                        {
                            if (context.Request.Headers.TryGetValue(TestPeerHeader, out var peer))
                                context.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());

                            return next(context);
                        });

                        // The order of ApplicationServiceExtensions.ConfigureMiddleware.
                        if (forwarding is not null)
                        {
                            app.UseMiddleware<ConnectionPeerMiddleware>(forwarding);
                            app.UseForwardedHeaders(forwarding);
                        }

                        app.UseRouting();
                        app.UseMiddleware<LegacyBearerGuardMiddleware>();
                        app.UseAuthentication();
                        app.UseMiddleware<ApiTokenUsageMiddleware>();
                        app.UseAuthorization();
                        app.UseMiddleware<UserProcessorMiddleware>();
                        app.UseEndpoints(endpoints =>
                        {
                            LogStoreStartup.MapLogReadGate(endpoints);

                            endpoints.MapGet(LegacyPath, () => "legacy page").RequireAuthorization();
                            endpoints.MapGet(SignInPath, async context =>
                            {
                                var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, context.Request.Query["name"].ToString())],
                                    CookieAuthenticationDefaults.AuthenticationScheme);

                                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
                            });
                        });
                    });
                })
                .Build();

            host.Start();
            _hosts.Add(host);
            return host;
        }

        private HttpClient Client(IHost host = null) => (host ?? DefaultHost).GetTestClient();

        private async Task<HttpClient> WebClientAsync(User user, IHost host = null)
        {
            var client = Client(host);

            using var signIn = await client.GetAsync($"{SignInPath}?name={Uri.EscapeDataString(user.Name)}");
            var cookie = signIn.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

            client.DefaultRequestHeaders.Add("Cookie", cookie);
            return client;
        }

        private HttpClient ApiClient(string credential, IHost host = null)
        {
            var client = Client(host);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            return client;
        }

        // As Caddy's forward_auth asks: GET from the trusted proxy, the client's headers, the original URI.
        private Task<HttpResponseMessage> GateAsync(HttpClient client, string className = "short", bool tenants = false, string peer = ProxyPeer,
            Action<HttpRequestMessage> configure = null) =>
            SendAsync(client, $"{LogReadGateService.EndpointPath}?class={className}{(tenants ? "&tenants=1" : "")}", peer, configure);

        private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string peer = ProxyPeer, Action<HttpRequestMessage> configure = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);

            request.Headers.Add(TestPeerHeader, peer);
            request.Headers.Add("X-Forwarded-For", "203.0.113.7");
            configure?.Invoke(request);

            return await client.SendAsync(request);
        }

        private static string Header(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
    }
}
