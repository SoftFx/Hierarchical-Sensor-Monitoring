using System.Security.Claims;
using HSMServer.Authentication;
using HSMServer.Model.Authentication;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>
    /// Who may read and change product logs through <see cref="ProductLogsAdministrationService"/> (#2043). Administrators
    /// only, reads included. The default is the token rule of the server settings (<see cref="TokenProductLogsAccess"/>);
    /// the admin page passes <see cref="CookieAdminAccess"/>, because the token evaluator resolves API-token principals
    /// only. <c>/api/v1</c> and <c>/mcp</c> never pass one: they stay bearer-only.
    /// </summary>
    public interface IProductLogsAccess
    {
        bool CanRead { get; }

        bool CanWrite { get; }
    }


    // The default: the server-settings rule over the caller's HsmApiToken principal (an administrator's token reads, a
    // read-write one writes). Each property asks the evaluator, which records a denial, so each is read once per call.
    internal sealed class TokenProductLogsAccess(IApiTokenAuthorizationService authorization, ClaimsPrincipal caller) : IProductLogsAccess
    {
        public bool CanRead => authorization.AuthorizeServerSettingsRead(caller) == ApiTokenAuthorization.Allowed;

        public bool CanWrite => authorization.AuthorizeServerSettingsWrite(caller) == ApiTokenAuthorization.Allowed;
    }


    // The cookie twin for the admin page: the web user's live IsAdmin, read when asked, not when built (the user the
    // request resolved is the stored one, so a role taken away applies at once). A web session has no read-only form.
    internal sealed class CookieAdminAccess(User user) : IProductLogsAccess
    {
        public bool CanRead => user is { IsAdmin: true };

        public bool CanWrite => user is { IsAdmin: true };
    }
}
