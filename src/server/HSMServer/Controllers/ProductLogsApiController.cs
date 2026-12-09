using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Authentication;
using HSMServer.Filters;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.ProductLogs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace HSMServer.Controllers
{
    /// <summary>
    /// Product logs (#2037): the log names, sources and product type of a product, the product types with their masking,
    /// parsing and class-routing rules, the masking rules of all types, the log tenant of a folder, and the names found
    /// in the log store. HSM configures Vector on the hosts from these; no log line passes through HSM. Administrators
    /// only, on every action; every change is recorded in the journal (kind productLogs).
    /// </summary>
    // Thin on purpose: routing + the uniform contract; the rules live in ProductLogsAdministrationService, shared with
    // the MCP tools. Bearer token only, like the rest of the management area.
    [ApiController]
    [ManagementApi]
    [Authorize(Policy = HsmApiTokenDefaults.ManagementPolicy)]
    [Route("api/v1")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class ProductLogsApiController : ControllerBase
    {
        private readonly ProductLogsAdministrationService _service;

        public ProductLogsApiController(ProductLogsAdministrationService service) => _service = service;


        /// <summary>
        /// The log model of a root product: its product type, its log names (its own name first, then the names it was
        /// given or kept from a rename), its own log sources and the sources its hosts read in effect. Administrators only.
        /// </summary>
        [HttpGet("products/{productId:guid}/logs")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetProductLogs(Guid productId) => _service.GetProduct(productId, User).ToActionResult();

        /// <summary>
        /// Sets the product type of a product (null or empty: none): its hosts then read the type's sources and run its
        /// rules. Administrators only.
        /// </summary>
        [HttpPut("products/{productId:guid}/logs/type")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult SetProductLogType(Guid productId, [FromBody] SetProductLogTypeRequestDto request) =>
            _service.SetProductType(productId, request, User).ToActionResult();

        /// <summary>
        /// Adds a log name to a product: lines stored under that name (in the given tenant, or the folder's) belong to it.
        /// A name is one product's only; another product's name or log name answers 409. Administrators only.
        /// </summary>
        [HttpPost("products/{productId:guid}/logs/names")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult AddLogName(Guid productId, [FromBody] AddLogNameRequestDto request) =>
            _service.AddLogName(productId, request, User).ToActionResult();

        /// <summary>
        /// Removes a log name of a product (in every tenant when none is given); the product's own name stays.
        /// Administrators only.
        /// </summary>
        [HttpDelete("products/{productId:guid}/logs/names")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult RemoveLogName(Guid productId, [FromQuery] string name, [FromQuery] string tenant = null) =>
            _service.RemoveLogName(productId, name, tenant, User).ToActionResult();

        /// <summary>
        /// Replaces the product's own log sources and the ids of its type's sources it does not read. A Windows Event Log
        /// channel may be in one source of the product only. Pass expectedRevision (the revision of the product's log
        /// model, from GET) to refuse a change made over a newer one, and expectedTypeRevision (productTypeRevision, from
        /// GET) to refuse disabled ids chosen against an older version of the product's type (409). Administrators only.
        /// </summary>
        [HttpPut("products/{productId:guid}/logs/sources")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult SetProductLogSources(Guid productId, [FromBody] SetProductLogSourcesRequestDto request) =>
            _service.SetProductSources(productId, request, User).ToActionResult();

        /// <summary>
        /// The product's module table (#2118) with the state of each module: its kinds in the product's type, what the server
        /// composed for the folder's platform and what each host reports, and the kinds a module declared on its reported row (read-only; read unless the type has a kind of the same name in the module). Administrators only.
        /// </summary>
        [HttpGet("products/{productId:guid}/logs/modules")]
        [ProducesResponseType(typeof(ProductModuleLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetProductLogModules(Guid productId) =>
            _service.GetProductModules(productId, User).ToActionResult();

        /// <summary>
        /// Replaces the product's module table (#2118): rows of a module name and its log folder (an absolute Linux or
        /// Windows folder). A module is read through the kinds its product type names for it. Pass expectedRevision (of the
        /// product's log model, from GET) to refuse a change made over a newer one (409). Administrators only.
        /// </summary>
        [HttpPut("products/{productId:guid}/logs/modules")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult SetProductLogModules(Guid productId, [FromBody] SetProductLogModulesRequestDto request) =>
            _service.SetProductModules(productId, request, User).ToActionResult();

        /// <summary>
        /// Removes a row of the product's module table that a module's collector reported (#2118): the module's row from
        /// that host, or with no host its row for every host (a host that is gone or renamed). Nothing removes such a row
        /// on its own; if the module reports its folder again, the row comes back. Pass expectedRevision (of the product's
        /// log model, from GET) to refuse a change made over a newer one (409). A row that does not exist is a 404 whose
        /// message names it. Administrators only.
        /// </summary>
        [HttpDelete("products/{productId:guid}/logs/modules/reported")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult RemoveReportedProductLogModule(Guid productId, [FromQuery] string module, [FromQuery] string host = null,
            [FromQuery] long? expectedRevision = null) =>
            _service.RemoveReportedModuleFolder(productId, new RemoveReportedModuleFolderRequestDto { Module = module, Host = host, ExpectedRevision = expectedRevision }, User)
                .ToActionResultNamingTheMissingPart();

        /// <summary>
        /// The transforms of the host Vector configuration the product's rules make (masking first, then parsing, then
        /// the class routes), with their revision. Administrators only.
        /// </summary>
        [HttpGet("products/{productId:guid}/logs/hostRules")]
        [ProducesResponseType(typeof(ProductLogHostRulesDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetProductLogHostRules(Guid productId) => _service.GetHostRules(productId, User).ToActionResult();

        /// <summary>
        /// The host configuration of the product's agents (#2038): its state, version and files, what became of each source,
        /// the keys that fetched it since the server started, and the version each host reports as applied or refused. The
        /// write logins are not shown. Administrators only.
        /// </summary>
        [HttpGet("products/{productId:guid}/logs/hosts")]
        [ProducesResponseType(typeof(ProductLogHostsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetProductLogHosts(Guid productId) => _service.GetHosts(productId, User).ToActionResult();

        /// <summary>
        /// The sensors from logs of a product (#2041): its type's log-based sensors with their revision, the streams found in
        /// its logs (posted under .logs/&lt;module&gt;/&lt;kind&gt;), and the jobs that read them: the end of the last
        /// window each posted, its last error and next attempt. Administrators only.
        /// </summary>
        [HttpGet("products/{productId:guid}/logs/sensors")]
        [ProducesResponseType(typeof(ProductLogSensorsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetProductLogSensors(Guid productId) => _service.GetProductSensors(productId, User).ToActionResult();


        /// <summary>
        /// Every log name: each product's own name, the names products were given or kept, and the names deleted products
        /// left (orphaned=true lists only those). Administrators only.
        /// </summary>
        [HttpGet("logs/names")]
        [ProducesResponseType(typeof(IReadOnlyList<LogNameListItemDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetLogNames([FromQuery] bool orphaned = false) => _service.GetLogNames(orphaned, User).ToActionResult();

        /// <summary>
        /// Releases the log names a deleted product left: another product may take them afterwards. Administrators only.
        /// </summary>
        [HttpDelete("logs/names/orphaned/{productId:guid}")]
        [ProducesResponseType(typeof(ReleasedLogNamesDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult ReleaseOrphanedLogNames(Guid productId) => _service.ReleaseOrphanedNames(productId, User).ToActionResult();

        /// <summary>
        /// The values of the name field the last hourly listing of the log store found, each with the product it belongs
        /// to (none: attach it by adding it as a log name). Empty while no store is configured. Administrators only.
        /// </summary>
        [HttpGet("logs/storeNames")]
        [ProducesResponseType(typeof(StoreLogNamesDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetStoreLogNames() => _service.GetStoreNames(User).ToActionResult();

        /// <summary>
        /// The store of product logs as this server is set up for it: the mode (off, existing, bundled), how readers outside
        /// HSM reach it (readPath: store, gate, none, off), the default class, and each storage class with its retention in
        /// days, its disk cap, its tenants with their stream fields, its name field and whether lines can be deleted by
        /// filter; per class also the last sample of its disk (every 5 minutes). With hits=true, each class's lines per UTC day
        /// over its retention and the oldest day it keeps, read from the store and kept for 10 minutes. No address, login or
        /// secret. Administrators only.
        /// </summary>
        [HttpGet("logs/store")]
        [ProducesResponseType(typeof(LogStoreDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> GetLogStore(bool hits = false, CancellationToken token = default) =>
            (await _service.GetStoreAsync(hits, User, token)).ToActionResult();

        /// <summary>
        /// The volumes of the store over a window (1h, 24h or 7d; default 24h): per storage class, the lines and the bytes of
        /// the message per log name, module and kind, largest first (at most 1000 per tenant: truncated), with the product
        /// each name belongs to. Read from the store only when asked, kept for 10 minutes per class and window, one query of a
        /// class at a time; a class the store did not answer for says so by its status. Administrators only.
        /// </summary>
        [HttpGet("logs/volumes")]
        [ProducesResponseType(typeof(LogVolumesDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> GetLogVolumes(string window = null, CancellationToken token = default) =>
            (await _service.GetVolumesAsync(window, User, token)).ToActionResult();

        /// <summary>
        /// The hosts of every product that report their host configuration: product, host, platform, the version reported
        /// and the one composed now, whether it was applied (state: current, behind, notApplied, unknown), the problem, the
        /// sources the platform's configuration leaves out, and when the host last reported. Filtered by productId, platform
        /// (linux, windows, unknown) and state; paged by offset and limit (1 to 500, default 100). Administrators only.
        /// </summary>
        [HttpGet("logs/hosts")]
        [ProducesResponseType(typeof(LogHostsListDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetLogHosts(Guid? productId = null, string platform = null, string state = null, int? offset = null, int? limit = null) =>
            _service.GetLogHosts(productId, platform, state, offset, limit, User).ToActionResult();

        /// <summary>
        /// Step 1 of a deletion of stored lines by filter: counts what it would delete and answers the token that confirms it.
        /// Give exactly one of productId (the product's log names, each in its tenant) or name (one value of the name field,
        /// in tenant or every tenant); optionally storageClass, module and kind (exact), the window from/to (from omitted:
        /// the oldest line; to omitted: now) and extra, a LogsQL filter (at most 4 KB, no '|' even inside quotes, no SECRET[,
        /// no _time, no '#', balanced quotes and parentheses). The server builds the filter: names AND module AND kind
        /// AND _time AND (extra), per class and tenant, and counts its lines with the class's read login (the total and the
        /// largest 100 groups by name, module and kind). The answer carries the window as rounded (send it back), the
        /// filter of each task and confirmationToken, valid for this user for 10 minutes and once; none when a class could
        /// not be counted (its status says why) or there is nothing to delete. Nothing is deleted. A class of an existing
        /// store without a delete login answers 409. Administrators with write rights only.
        /// </summary>
        [HttpPost("logs/deletions/preview")]
        [ProducesResponseType(typeof(LogDeletionPreviewDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> PreviewLogDeletion([FromBody] LogDeletionRequestDto request, CancellationToken token) =>
            (await _service.PreviewLogDeletionAsync(request, User, token)).ToActionResult();

        /// <summary>
        /// Step 2: runs a deletion previewed with logs/deletions/preview. Send the same request, with from and to as the
        /// preview answered them, and its confirmationToken. The server builds the filter again; a token of another filter,
        /// window, class or user, an expired one or one already used is refused (422 under confirmationToken). Each class and
        /// tenant starts one task in the store, which deletes in the background; the answer has each task's id, or the status
        /// of a call the store refused (409 when none started). Each task is journaled: who, class, tenant, task, the lines
        /// counted at the preview and the filter. Deleted lines cannot be restored. Administrators with write rights only.
        /// </summary>
        [HttpPost("logs/deletions")]
        [ProducesResponseType(typeof(LogDeletionRunDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> RunLogDeletion([FromBody] RunLogDeletionRequestDto request, CancellationToken token) =>
            (await _service.RunLogDeletionAsync(request, User, token)).ToActionResult();

        /// <summary>
        /// The deletions the store runs now, per storage class and of the class's own tenants, with their filter as the store
        /// normalized it, and those this server started since it started (recent; the journal keeps every one). A class
        /// without deletion (an existing store without a delete login) says so and the store is not asked. Administrators only.
        /// </summary>
        [HttpGet("logs/deletions")]
        [ProducesResponseType(typeof(LogDeletionsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> GetLogDeletions(CancellationToken token) =>
            (await _service.GetLogDeletionsAsync(User, token)).ToActionResult();

        /// <summary>
        /// Stops a running deletion of a storage class (?storageClass=). 404 unless the id is among the class's running tasks
        /// in one of its tenants. Lines already deleted stay deleted. Journaled. Administrators with write rights only.
        /// </summary>
        [HttpDelete("logs/deletions/{id}")]
        [ProducesResponseType(typeof(LogDeletionStoppedDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> StopLogDeletion(string id, [FromQuery] string storageClass, CancellationToken token) =>
            (await _service.StopLogDeletionAsync(storageClass, id, User, token)).ToActionResult();

        /// <summary>The masking rules of all product types: they run on every host first. Administrators only.</summary>
        [HttpGet("logs/maskingRules")]
        [ProducesResponseType(typeof(LogMaskingRulesDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetLogMaskingRules() => _service.GetMaskingRules(User).ToActionResult();

        /// <summary>
        /// Replaces the masking rules of all product types. Pass expectedRevision to refuse a change made over newer rules
        /// (409). Administrators only.
        /// </summary>
        [HttpPut("logs/maskingRules")]
        [ProducesResponseType(typeof(LogMaskingRulesDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult SetLogMaskingRules([FromBody] SetLogMaskingRulesRequestDto request) =>
            _service.SetMaskingRules(request, User).ToActionResult();


        /// <summary>The product types. Administrators only.</summary>
        [HttpGet("logProductTypes")]
        [ProducesResponseType(typeof(IReadOnlyList<LogProductTypeDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetLogProductTypes() => _service.GetProductTypes(User).ToActionResult();

        /// <summary>A product type with its sources and rules, and the products of the type. Administrators only.</summary>
        [HttpGet("logProductTypes/{name}")]
        [ProducesResponseType(typeof(LogProductTypeDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetLogProductType(string name) => _service.GetProductType(name, User).ToActionResult();

        /// <summary>
        /// Creates a product type: a name of lower-case letters, digits, '-' and '_', and a description. Administrators only.
        /// </summary>
        [HttpPost("logProductTypes")]
        [ProducesResponseType(typeof(LogProductTypeDto), StatusCodes.Status201Created)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult CreateLogProductType([FromBody] CreateLogProductTypeRequestDto request)
        {
            var result = _service.CreateProductType(request, User);

            return result.Success
                ? CreatedAtAction(nameof(GetLogProductType), new { name = result.Value.Name }, result.Value)
                : PolicyWriteResult.ToActionResult(result.Failure);
        }

        /// <summary>Changes the description of a product type. Administrators only.</summary>
        [HttpPatch("logProductTypes/{name}")]
        [ProducesResponseType(typeof(LogProductTypeDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult UpdateLogProductType(string name, [FromBody] UpdateLogProductTypeRequestDto request) =>
            _service.UpdateProductType(name, request, User).ToActionResult();

        /// <summary>Deletes a product type no product has. Administrators only.</summary>
        [HttpDelete("logProductTypes/{name}")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult DeleteLogProductType(string name)
        {
            var result = _service.DeleteProductType(name, User);

            return result.Success ? NoContent() : PolicyWriteResult.ToActionResult(result.Failure);
        }

        /// <summary>
        /// Replaces the log sources every product of the type reads. Pass expectedRevision (of the type) to refuse a change
        /// made over a newer one (409). Administrators only.
        /// </summary>
        [HttpPut("logProductTypes/{name}/sources")]
        [ProducesResponseType(typeof(LogProductTypeDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult SetLogProductTypeSources(string name, [FromBody] SetLogProductTypeSourcesRequestDto request) =>
            _service.SetProductTypeSources(name, request, User).ToActionResult();

        /// <summary>
        /// Replaces the tree of a product type (#2118): modules, each with its kinds (a name, the value of the field kind; a
        /// file mask under the module's folder naming .log or .csv files; the parsing it chose by name), and the parsings (a
        /// name, the start of a record, VRL). The VRL is checked against the agents' deny-list; whether it compiles is
        /// checked by each host. switchedOffKinds (#2118 part 5e): the kinds the modules declare that are read on no product
        /// of the type, each a module and a kind name; left out, the type keeps the ones it has; an empty list switches every
        /// one on again. Pass expectedRevision (of the type) to refuse a change made over a newer one (409).
        /// Administrators only.
        /// </summary>
        [HttpPut("logProductTypes/{name}/modules")]
        [ProducesResponseType(typeof(LogProductTypeDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult SetLogProductTypeModules(string name, [FromBody] SetLogProductTypeModulesRequestDto request) =>
            _service.SetProductTypeModules(name, request, User).ToActionResult();

        /// <summary>
        /// Replaces the rules of a product type as a whole: masking rules, parsing rules, class routes and the default
        /// class. No rule may write a field the host configuration sets (product, product_type, host, module, kind)
        /// or a reserved one; a refused set leaves the previous one in force. Pass expectedRevision to refuse a change
        /// made over a newer one (409). Administrators only.
        /// </summary>
        [HttpPut("logProductTypes/{name}/rules")]
        [ProducesResponseType(typeof(LogProductTypeDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult SetLogProductTypeRules(string name, [FromBody] SetLogProductTypeRulesRequestDto request) =>
            _service.SetProductTypeRules(name, request, User).ToActionResult();

        /// <summary>
        /// Previews a product type's rules (#2043): what a host would make of lines with them. Pass the draft as rules (the
        /// shape of PUT .../rules; null previews the saved ones) and either up to 50 lines (message at most 32 KB, module,
        /// log) or fromStore: true for the most recent lines (at most 50, of the last 24 hours) of the type's products, read
        /// with each class's read login. The masking in force always runs first; the draft's masking rules run after it. Per
        /// line the answer has the masked message (never the line as sent), the fields the rules produced, the rules that
        /// fired, ruleFailed, maskingFailed, dropped and the storage class. Computed in .NET by mirroring the host's VRL
        /// (engine "dotnet", approximate: true); a rule it cannot evaluate as Vector would is listed in ruleProblems. Nothing
        /// is stored, cached or logged; the preview is journaled without its lines. Administrators only. The whole preview
        /// has 20 s: lines past it are counted in notPreviewed, and deadlinePassed says so. A body over about 14 MiB
        /// (MaxPreviewBodyBytes) is a 413 before it is read.
        /// </summary>
        [HttpPost("logProductTypes/{name}/rules/preview")]
        [ProducesResponseType(typeof(LogRulesPreviewDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status413PayloadTooLarge)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status503ServiceUnavailable)]
        [BoundedBody(ProductLogsAdministrationService.MaxPreviewBodyBytes)]
        public async Task<IActionResult> PreviewLogProductTypeRules(string name, [FromBody] PreviewLogProductTypeRulesRequestDto request,
            CancellationToken token) =>
            (await _service.PreviewProductTypeRulesAsync(name, request, User, token)).ToActionResult();

        /// <summary>The log-based sensors of a product type (#2041), with their revision. Administrators only.</summary>
        [HttpGet("logProductTypes/{name}/sensors")]
        [ProducesResponseType(typeof(LogTypeSensorsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetLogProductTypeSensors(string name) => _service.GetProductTypeSensors(name, User).ToActionResult();

        /// <summary>
        /// Replaces the log-based sensors of a product type as a whole (at most 20): each a statistic (count, sum, min, max,
        /// avg, rate) of the lines a LogsQL filter selects (no pipe, no _time filter), over a window that ends at every
        /// period boundary, posted per stream under .logs/&lt;module&gt;/&lt;kind&gt;/&lt;name&gt; or per product under
        /// .logs/&lt;name&gt;. The store runs each query once before the save: a query it refuses answers 422. Saving
        /// changes no host configuration. Pass expectedRevision to refuse a change made over a newer one (409).
        /// Administrators only.
        /// </summary>
        [HttpPut("logProductTypes/{name}/sensors")]
        [ProducesResponseType(typeof(LogTypeSensorsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> SetLogProductTypeSensors(string name, [FromBody] SetLogProductTypeSensorsRequestDto request,
            CancellationToken token) =>
            (await _service.SetProductTypeSensorsAsync(name, request, User, token)).ToActionResult();

        /// <summary>The saved queries of a product type (#2043), with their revision. Administrators only.</summary>
        [HttpGet("logProductTypes/{name}/queries")]
        [ProducesResponseType(typeof(LogTypeQueriesDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetLogProductTypeQueries(string name) => _service.GetProductTypeQueries(name, User).ToActionResult();

        /// <summary>
        /// Replaces the saved queries of a product type as a whole (at most 50): each a LogsQL query (pipes allowed, at most
        /// 4 KB, no SECRET[) with a name (1 to 64 characters, no '/' or '\', unique ignoring case), an optional description
        /// and the language "logsql". The log catalog gives them to every reader of the type's products. The store runs each
        /// query once before the save: a query it refuses answers 422; one it could not check in time is saved and named in
        /// "unchecked". Saving changes no host configuration. Pass expectedRevision to refuse a change made over a newer one
        /// (409). Administrators only.
        /// </summary>
        [HttpPut("logProductTypes/{name}/queries")]
        [ProducesResponseType(typeof(LogTypeQueriesDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> SetLogProductTypeQueries(string name, [FromBody] SetLogProductTypeQueriesRequestDto request,
            CancellationToken token) =>
            (await _service.SetProductTypeQueriesAsync(name, request, User, token)).ToActionResult();


        /// <summary>The log tenant of a folder's products (AccountID:ProjectID). Administrators only.</summary>
        [HttpGet("folders/{folderId:guid}/logTenant")]
        [ProducesResponseType(typeof(FolderLogTenantDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetFolderLogTenant(Guid folderId) => _service.GetFolderTenant(folderId, User).ToActionResult();

        /// <summary>
        /// Sets the log tenant of a folder's products (null or empty: the shared default). Refused (409) once a product of
        /// the folder has logs in use: stored lines cannot move to another tenant. Administrators only.
        /// </summary>
        [HttpPut("folders/{folderId:guid}/logTenant")]
        [ProducesResponseType(typeof(FolderLogTenantDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult SetFolderLogTenant(Guid folderId, [FromBody] SetFolderLogTenantRequestDto request) =>
            _service.SetFolderTenant(folderId, request, User).ToActionResult();
    }
}
