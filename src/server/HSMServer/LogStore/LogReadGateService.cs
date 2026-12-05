using HSMServer.Authentication;
using HSMServer.Core.Cache;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Read;
using HSMServer.Middleware;
using HSMServer.Model.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace HSMServer.LogStore
{
    /// <summary>What the gate answers Caddy: a status and the headers Caddy copies (on 200) or passes to the client.</summary>
    public sealed record LogGateAnswer(int Status, IReadOnlyList<KeyValuePair<string, string>> Headers)
    {
        public string this[string header] => Headers.FirstOrDefault(h => string.Equals(h.Key, header, StringComparison.OrdinalIgnoreCase)).Value;
    }


    /// <summary>
    /// The read gate of the bundled log store (#2039, ADR-0026 points 21–23). Caddy asks it with <c>forward_auth</c> before
    /// every query and every vmui request under <c>/logs/&lt;class&gt;/</c>; it answers who reads and with what: the tenant
    /// and the mandatory filter of the reader's log names, which Caddy forces into the request. No log byte and no static
    /// byte passes through the app.
    /// </summary>
    // The reader is an HSM API token (hsm_pat_ bearer, authenticated through the HsmApiToken scheme; the token wins over a
    // cookie, and an invalid token is never replaced by the cookie) or the web session. Rights follow large files: a web
    // user reads the root products it sees (User.IsProductAvailable), a token reads as its live owner. Access keys are no
    // credential here. Nothing is cached: a role removed between two requests counts on the second.
    public sealed class LogReadGateService
    {
        public const string EndpointPath = "/logs-gate";

        public const string AccountHeader = "X-Hsm-Logs-Account";
        public const string ProjectHeader = "X-Hsm-Logs-Project";
        public const string FilterHeader = "X-Hsm-Logs-Filter";
        public const string TenantsHeader = "X-Hsm-Logs-Tenants";

        // The original request's URI, sent by Caddy's forward_auth.
        public const string ForwardedUriHeader = "X-Forwarded-Uri";

        public const string LoginPath = "/Account/Index";

        private static readonly LogGateAnswer NotFound = new(StatusCodes.Status404NotFound, []);
        private static readonly LogGateAnswer Forbidden = new(StatusCodes.Status403Forbidden, []);
        private static readonly LogGateAnswer Unauthorized = new(StatusCodes.Status401Unauthorized, [new(HeaderNames.WWWAuthenticate, "Bearer")]);

        private readonly LogStoreOptions _options;
        private readonly ILogReadableNames _names;
        private readonly ITreeValuesCache _cache;
        private readonly IApiTokenAuthorizationService _authorization;


        public LogReadGateService(LogStoreOptions options, ILogReadableNames names, ITreeValuesCache cache, IApiTokenAuthorizationService authorization)
        {
            _options = options ?? LogStoreOptions.Off;
            _names = names ?? throw new ArgumentNullException(nameof(names));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        }


        public async Task<LogGateAnswer> AnswerAsync(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            // 404 before anything about the reader: the gate exists only for the bundled store, only for HSM's own Caddy,
            // and only for a class of the store.
            if (_options.Mode != LogStoreMode.Bundled || !ConnectionPeerMiddleware.CameThroughTrustedProxy(context))
                return NotFound;

            var classes = context.Request.Query["class"];

            if (classes.Count != 1 || !_options.Classes.Contains(classes[0], StringComparer.Ordinal))
                return NotFound;

            var reader = await ResolveReaderAsync(context);

            if (reader.InvalidToken)
                return Unauthorized;

            if (reader.User is not { } user)
                return IsPageLoad(context.Request) ? RedirectToLogin(context.Request) : Unauthorized;

            var names = user.IsAdmin ? null : _names.GetReadableNames(VisibleRootProducts(user));
            var decision = LogReadGate.Decide(user.IsAdmin, names, classes[0], RequestedTenant(context.Request), _options);

            switch (decision.Outcome)
            {
                case LogReadOutcome.Allowed:
                    break;
                case LogReadOutcome.NoAccess:
                    return Forbidden;
                default:
                    return NotFound;
            }

            List<KeyValuePair<string, string>> headers =
            [
                new(AccountHeader, decision.Tenant.AccountId.ToString(CultureInfo.InvariantCulture)),
                new(ProjectHeader, decision.Tenant.ProjectId.ToString(CultureInfo.InvariantCulture)),
                new(FilterHeader, decision.Filter),
            ];

            if (context.Request.Query["tenants"] == "1")
                headers.Add(new(TenantsHeader, TenantIdsJson(decision.Tenants)));

            return new LogGateAnswer(StatusCodes.Status200OK, headers);
        }

        /// <summary>The answer of VictoriaLogs' /select/tenant_ids for these tenants: what vmui lists.</summary>
        public static string TenantIdsJson(IEnumerable<LogTenant> tenants)
        {
            var json = new StringBuilder("[");

            foreach (var tenant in tenants)
            {
                if (json.Length > 1)
                    json.Append(',');

                json.Append(CultureInfo.InvariantCulture, $"{{\"account_id\":{tenant.AccountId},\"project_id\":{tenant.ProjectId}}}");
            }

            return json.Append(']').ToString();
        }


        private readonly record struct Reader(User User, bool InvalidToken);

        // An HSM token anywhere in Authorization decides alone: it authenticates, or the request is refused (never the
        // cookie instead). Without one, the web session that UserProcessorMiddleware resolved, or nobody.
        private async Task<Reader> ResolveReaderAsync(HttpContext context)
        {
            if (LegacyBearerGuardMiddleware.ContainsHsmBearer(context.Request.Headers))
            {
                var result = await context.AuthenticateAsync(HsmApiTokenDefaults.AuthenticationScheme);

                if (!result.Succeeded || !_authorization.TryResolveOwner(result.Principal, out var owner))
                    return new Reader(null, true);

                // The token principal on the request, as the management policy puts it there: usage monitoring attributes
                // the request to the token, and nothing after this sees the cookie user instead.
                context.User = result.Principal;

                return new Reader(owner, false);
            }

            return new Reader(context.User as User, false);
        }

        // The root products the user sees, the rule of the web tree (User.IsProductAvailable) that a token's owner is held
        // to as well (ApiTokenAuthorizationService.OwnerCanSee).
        private IEnumerable<Guid> VisibleRootProducts(User user) =>
            _cache.GetProducts().Where(p => p.IsRoot && user.IsProductAvailable(p.Id)).Select(p => p.Id);

        // vmui sends the tenant it shows with every request; a request that names none takes the reader's first tenant.
        private static LogTenant? RequestedTenant(HttpRequest request)
        {
            if (!TryReadUInt(request.Headers["AccountID"], out var account))
                return null;

            var project = 0u;

            if (request.Headers.ContainsKey("ProjectID") && !TryReadUInt(request.Headers["ProjectID"], out project))
                return null;

            return new LogTenant(account, project);
        }

        private static bool TryReadUInt(Microsoft.Extensions.Primitives.StringValues values, out uint value)
        {
            value = 0;

            return values.Count == 1 && uint.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        // A browser loading a page (vmui) is sent to the login page; a script or vmui's own fetch gets 401.
        private static bool IsPageLoad(HttpRequest request) =>
            string.Equals(request.Headers["Sec-Fetch-Mode"].ToString(), "navigate", StringComparison.OrdinalIgnoreCase) ||
            request.Headers[HeaderNames.Accept].Any(accept => accept?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true);

        private static LogGateAnswer RedirectToLogin(HttpRequest request)
        {
            var location = LoginPath;
            var uri = request.Headers[ForwardedUriHeader];

            if (uri.Count == 1 && IsLocal(uri[0]))
                location += "?ReturnUrl=" + Uri.EscapeDataString(uri[0]);

            return new LogGateAnswer(StatusCodes.Status302Found, [new(HeaderNames.Location, location)]);
        }

        // A path on this site: one leading slash, not "//" or "/\" (another host), no control characters.
        private static bool IsLocal(string uri) =>
            !string.IsNullOrEmpty(uri) && uri[0] == '/' && (uri.Length == 1 || uri[1] is not ('/' or '\\')) && !uri.Any(char.IsControl);
    }
}
