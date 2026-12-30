using System;
using System.Linq;
using System.Threading.Tasks;
using HSMServer.Authentication;
using HSMServer.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace HSMServer.Middleware
{
    // Fail-closed isolation guard (initiative step 3): an hsm_pat_ bearer credential sent
    // to anything outside the token-authenticated routes (/api/v1 and, since #1391, /mcp)
    // is rejected here, before MVC/Razor controller execution.
    // It performs no token lookup — the credential material only matters to the HsmApiToken
    // scheme — and answers a generic non-redirecting 401 so a legacy [Authorize] route can
    // never redirect it to the login page and a BaseController cast can never explode into
    // a 500 over it. Since #1353 the 401 carries the area's uniform JSON error body, so a
    // client that misplaces its token gets a machine-readable answer here too.
    public sealed class LegacyBearerGuardMiddleware(RequestDelegate next)
    {
        public Task InvokeAsync(HttpContext context)
        {
            if (IsTokenRoutePath(context.Request.Path))
                return next(context);

            if (ContainsHsmBearer(context.Request.Headers))
                return ManagementApiErrorResponses.WriteUnauthorized(context,
                    "A management API token is not accepted on this route.");

            return next(context);
        }

        // Header work only: the shared bearer unpacking plus a prefix check, with no
        // interaction with the token store on any path this guard takes. Each duplicated
        // Authorization value is inspected on its own (a joined ", "-string would parse as
        // its first value's scheme and hide the credential), and the version-independent
        // family prefix is matched, so a future hsm_pat_v2_ credential cannot slip past
        // this guard into the legacy pipeline either.
        internal static bool ContainsHsmBearer(IHeaderDictionary headers) =>
            headers.TryGetValue(HeaderNames.Authorization, out var values) &&
            values.Any(value => ApiTokenMaterial.TryReadBearerCredential(value, out var credential) &&
                                credential.StartsWith(ApiTokenMaterial.TokenFamilyPrefix, StringComparison.Ordinal));

        internal static bool IsManagementAreaPath(PathString path) =>
            path.StartsWithSegments(HsmApiTokenDefaults.ManagementAreaPath, StringComparison.OrdinalIgnoreCase);

        // /mcp is a token-authenticated route outside the /api/v1 AREA (no
        // [ManagementApi] marker, JSON-RPC errors, SDK-owned handler — #1391),
        // but it belongs to the same bearer credential family: the credential
        // is expected there, not misplaced. The exemption is the ENDPOINT, not
        // the prefix: MapMcp maps exactly this path, and anything else under
        // /mcp is not a token route — a credential there is misplaced and gets
        // the guard's 401 however the routing under the prefix evolves
        // (#1392 review, round 5). Case-insensitive like the area arm above —
        // endpoint routing matches path segments case-insensitively, so POST
        // /MCP reaches the handler and must not look like a misplaced token
        // here (#1392 review).
        //
        // The read gate of product logs (#2039) is the third: Caddy's forward_auth passes the
        // reader's own Authorization header to it, and an HSM token is a reader's credential
        // there. The exact path, like /mcp, and case-insensitive for the same reason.
        internal static bool IsTokenRoutePath(PathString path) =>
            IsManagementAreaPath(path) ||
            path.Equals((PathString)HsmMcp.EndpointPath, StringComparison.OrdinalIgnoreCase) ||
            IsLogReadGatePath(path);

        internal static bool IsLogReadGatePath(PathString path) =>
            path.Equals((PathString)LogStore.LogReadGateService.EndpointPath, StringComparison.OrdinalIgnoreCase);
    }
}
