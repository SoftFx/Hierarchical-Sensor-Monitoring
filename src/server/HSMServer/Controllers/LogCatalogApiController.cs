using System;
using HSMServer.Authentication;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.LogCatalog;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace HSMServer.Controllers
{
    /// <summary>
    /// The log catalog (#2042): where the logs of the products the token's owner may see are, and how to query them. For
    /// people and AI agents; every viewer of a product reads it, a read-only token included. Every answer carries the guide
    /// for reading product logs. HSM does not carry log lines: the reader queries the stores itself.
    /// </summary>
    // Thin on purpose: LogCatalogReadService is shared with the MCP tool get_log_catalog.
    [ApiController]
    [ManagementApi]
    [Authorize(Policy = HsmApiTokenDefaults.ManagementPolicy)]
    [Route("api/v1")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class LogCatalogApiController : ControllerBase
    {
        private readonly LogCatalogReadService _catalog;


        public LogCatalogApiController(LogCatalogReadService catalog)
        {
            _catalog = catalog;
        }


        /// <summary>
        /// The log catalog. Without productId: a page of the visible root products whose logs are in use, ordered by name.
        /// With productId: that root product, also when its logs are not in use (logsInUse false). Per product: its log
        /// names, one store per storage class and tenant holding them (query address, API, language, tenant headers,
        /// retention, the LogsQL filter of its names), class routes, the applications and logs declared and observed in
        /// the last 7 days, the fields to filter on. Never a write address, login, secret, source path or rule text. An
        /// unknown or invisible product answers the same 404.
        /// </summary>
        /// <param name="productId">Optional root product id.</param>
        /// <param name="page">1-based page (clamped to the last page).</param>
        /// <param name="pageSize">Page size, 1..200 (default 50).</param>
        [HttpGet("logs/catalog")]
        [ProducesResponseType(typeof(LogCatalogDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetLogCatalog(Guid? productId = null, int page = 1, int pageSize = ApiPagination.DefaultPageSize) =>
            _catalog.Read(productId, User, page, pageSize, HttpContext.RequestAborted).ToActionResult();
    }
}
