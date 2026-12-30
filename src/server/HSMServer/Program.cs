using FluentValidation.AspNetCore;
using HSMCommon.Constants;
using HSMServer.Authentication;
using HSMServer.Authentication.Sso;
using HSMServer.Mcp;
using HSMServer.Middleware;
using HSMServer.Model.ManagementApi;
using HSMServer.ServerConfiguration;
using HSMServer.ServiceExtensions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NLog;
using NLog.Extensions.Logging;
using NLog.LayoutRenderers;
using NLog.Web;
using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;


const string NLogConfigFileName = "nlog.config";

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

config.SetBasePath(ServerConfig.ConfigPath)
      .AddJsonFile(ServerConfig.ConfigName, true, reloadOnChange: true);

var serverConfig = new ServerConfig(config);

LayoutRenderer.Register("buildConfiguration", logEvent => builder.Environment.IsDevelopment() ? "Debug" : "Release");
LayoutRenderer.Register("infrastructureLogger", logEvent => CommonConstants.InfrastructureLoggerName);

NLogBuilder.ConfigureNLog(NLogConfigFileName);

// The age limit of HSM's own log archives (Logs.RetentionDays), set before the first write so that NLog's cleanup on
// opening each file already applies it.
var retainedLogTargets = HSMServer.Logging.LogArchiveRetention.Install(LogManager.LogFactory, serverConfig.Logs.EffectiveRetentionDays);

var logger = LogManager.GetLogger(CommonConstants.InfrastructureLoggerName);

var assembly = Assembly.GetExecutingAssembly();
var version = assembly.GetName().Version?.ToString();

logger.Info($"HSM Server {version} starting...");
logger.Info(serverConfig.Logs.EffectiveRetentionDays > 0
    ? $"Log archives of {string.Join(", ", retainedLogTargets)} are kept {serverConfig.Logs.EffectiveRetentionDays} days ({serverConfig.Logs.EffectiveRetentionSource}), besides the archive count limit of nlog.config."
    : $"Log archives of {string.Join(", ", retainedLogTargets)} have no age limit ({serverConfig.Logs.EffectiveRetentionSource}), only the archive count limit of nlog.config.");

builder.WebHost.ConfigureWebHost(serverConfig);

builder.Logging.ClearProviders()
               .SetMinimumLevel(LogLevel.Trace)
               .AddNLog()
               .AddNLogWeb();

builder.Host.UseNLog()
            .UseConsoleLifetime();


builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
                .Configure<IUserManager>((options, context) =>
                {
                    options.LoginPath = new PathString("/Account/Index");
                    options.Events = new MyCookieAuthenticationEvents(context);
                });

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddHsmApiTokenScheme()
                .AddHsmOidc(serverConfig.Oidc);

builder.Services.AddHsmApiTokenAuthorization();

// #1633: the Data Protection key ring (auth cookie + antiforgery tokens) lives in
// the mounted Config volume, so a container recreate (image upgrade, compose change,
// host rebuild) keeps existing sessions valid instead of losing the ring with the
// container filesystem. Keys at rest are unencrypted - the same volume already holds
// the TLS certificate and the LevelDB files; see features/server/authentication.
builder.Services.AddHsmDataProtection(Path.Combine(ServerConfig.ConfigPath, HsmDataProtectionServiceCollectionExtensions.KeysFolderName));

builder.Services.AddHsts(options =>
{
    options.Preload = true;
    options.IncludeSubDomains = true;
});

builder.Services.AddHsmMvc();

// #1353 (epic #1347): binding failures of the /api/v1 management controllers answer
// with the area's uniform JSON error contract instead of ValidationProblemDetails.
// Non-management ApiControllers (sensor-data, Grafana) DELEGATE to the captured
// framework default, so their wire shape (problem+json, type, traceId) is untouched.
builder.Services.Configure<ApiBehaviorOptions>(options =>
{
    options.InvalidModelStateResponseFactory =
        ManagementApiErrors.WrapBindingFailureFactory(options.InvalidModelStateResponseFactory);
});

builder.Services.AddFluentValidationAutoValidation()
                .AddFluentValidationClientsideAdapters();

builder.Services.AddHttpsRedirection(с => с.HttpsPort = serverConfig.Kestrel.Port);

builder.Services.AddApplicationServices(serverConfig)
                .Configure<MonitoringOptions>(config.GetSection(nameof(serverConfig.MonitoringOptions)));

builder.Services.Configure<HostOptions>(hostOptions =>
{
    hostOptions.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});

try
{
    var app = builder.Build();

    var cultureInfo = CultureInfo.InvariantCulture;

    CultureInfo.DefaultThreadCurrentCulture = cultureInfo;
    CultureInfo.DefaultThreadCurrentUICulture = cultureInfo;

    app.UseRequestLocalization(new RequestLocalizationOptions
    {
        DefaultRequestCulture = new Microsoft.AspNetCore.Localization.RequestCulture(cultureInfo),
        SupportedCultures = new[] { cultureInfo },
        SupportedUICultures = new[] { cultureInfo }
    });

    await app.Services.InitStorages();

    ForwardedHeadersOptions forwardedHeaders = null;

    if (serverConfig.TrustedProxiesIgnoredInSettingsFile is { } ignoredProxies)
        logger.Error($"{KestrelConfig.TrustedProxiesKey} = [{ignoredProxies}] in {ServerConfig.ConfigName} is IGNORED and has been removed from the file: " +
                     "it is read from the environment only (Kestrel__TrustedProxies=...), because the settings file is rewritten on every start.");

    if (serverConfig.LegacyApiTokensKillSwitchIgnored)
        logger.Warn($"ApiTokens.Enabled = false in {ServerConfig.ConfigName} is IGNORED and has been removed from the file: " +
                    "API tokens are now ON. Set ApiTokens.Disabled = true to keep them off, or run the emergency revoke-all.");

    if (serverConfig.LegacyKestrelPortKeysIgnored is { } legacyPorts)
        logger.Warn($"Kestrel keys {legacyPorts} in {ServerConfig.ConfigName} are IGNORED and have been removed from the file: " +
                    $"the server listens on the single Kestrel.{nameof(KestrelConfig.Port)} ({serverConfig.Kestrel.Port}, default {KestrelConfig.DefaultPort}). " +
                    "Set Kestrel.Port explicitly if you need a different port.");

    if (serverConfig.OidcClientSecretIgnoredInSettingsFile)
        logger.Error($"{OidcConfig.ClientSecretKey} in {ServerConfig.ConfigName} is IGNORED and has been removed from the file: " +
                     "the SSO client secret is read from the environment only (Oidc__ClientSecret=...).");

    if (serverConfig.OidcErrors.Count > 0)
        logger.Error($"SSO sign-in is OFF, the {OidcConfig.SectionName} section has errors: {string.Join(" ", serverConfig.OidcErrors)}");
    else if (serverConfig.Oidc.IsActive)
        logger.Info($"SSO sign-in is ON: provider {serverConfig.Oidc.Authority}, client {serverConfig.Oidc.ClientId}, redirect path {HsmOidcDefaults.CallbackPath}.");

    // Product logs (#2036): the store setting, and the bundled store's write logins, created before HSM listens so that
    // Caddy (which starts once HSM is healthy) finds them.
    HSMServer.LogStore.LogStoreStartup.Prepare(serverConfig, logger);

    if (serverConfig.Kestrel.TrustedProxies.Length > 0)
        forwardedHeaders = TrustedProxyOptionsFactory.Build(serverConfig.Kestrel.TrustedProxies);

    if (forwardedHeaders is not null)
        logger.Info($"Client IP is taken from X-Forwarded-For only for connections from: {TrustedProxyOptionsFactory.Describe(forwardedHeaders)}");
    else if (serverConfig.Kestrel.TrustedProxies.Length > 0)
        logger.Warn($"Kestrel.TrustedProxies [{string.Join(", ", serverConfig.Kestrel.TrustedProxies)}] resolved to no address: forwarded headers are DISABLED, client IPs are the connecting peer's.");
    else
        logger.Info("Kestrel.TrustedProxies is empty: client IPs are the connecting peer's (no proxy trusted).");

    app.ConfigureMiddleware(app.Environment.IsDevelopment(), forwardedHeaders);

    app.MapControllers();

    // The MCP endpoint (#1391): Streamable HTTP at /mcp, authorized by the SAME
    // HsmApiToken bearer policy as /api/v1 but deliberately OUTSIDE the area
    // guard — the SDK handler owns the route and errors follow MCP's JSON-RPC
    // semantics, not the uniform JSON contract. Fail-closed over the endpoint
    // family and bearer-exempt through the dedicated middleware (see
    // ApplicationServiceExtensions).
    app.MapMcp(HsmMcp.EndpointPath)
       .RequireAuthorization(HsmApiTokenDefaults.ManagementPolicy)
       // The SDK maps minimal-API endpoints; without this they would surface as
       // junk /mcp operations in the server's single OpenAPI document — the
       // doc is the REST agents' self-describing entry point and /mcp is not
       // theirs (#1392 review, round 4).
       .ExcludeFromDescription();

    // The read gate of the bundled log store (#2039): Caddy's forward_auth target, mapped only when the store is bundled.
    HSMServer.LogStore.LogStoreStartup.MapLogReadGate(app);

    app.MapControllerRoute(
        name: "Account",
        pattern: "{controller=Account}/{action}",
        defaults: new { controller = "Account" });

    app.MapControllerRoute(
        name: "Home",
        pattern: "{controller=Home}/{action=Index}");

    app.MapControllerRoute(
        name: "DashboardsPanelEdit",
        pattern: "{controller=Dashboards}/{dashboardId?}/{panelId?}");

    app.Run();
}
catch (Exception ex)
{
    logger.Fatal(ex, "Program stopped because of an exception");
    throw;
}
finally
{
    NLog.LogManager.Shutdown();
}