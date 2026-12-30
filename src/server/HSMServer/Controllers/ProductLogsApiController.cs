using System;
using System.Collections.Generic;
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
    /// in the log store. HSM configures Vector on the hosts from these; no log line passes through these routes. Administrators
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
        /// Moves the product's own sources (the convention entries excepted) into the source list of its product type,
        /// under the same ids, and takes them off the product: the hosts keep their read positions and the product's host
        /// configuration stays the same; every product of the type reads them from now on. Nothing to move changes nothing.
        /// A product without a type answers 422. Pass expectedRevision and expectedTypeRevision (revision and
        /// productTypeRevision, from GET) to refuse a move over a newer product or type (409). Administrators only.
        /// </summary>
        [HttpPost("products/{productId:guid}/logs/moveSourcesToType")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult MoveLogSourcesToType(Guid productId, [FromBody] MoveProductLogSourcesToTypeRequestDto request) =>
            _service.MoveSourcesToType(productId, request, User).ToActionResult();

        /// <summary>
        /// Makes a product type from a product without one: a new type of the given name takes the product's own sources
        /// (the convention entries excepted) under the same ids, and becomes the product's type, in one write. A product
        /// with a type answers 422, a name taken 409. Pass expectedRevision (revision, from GET) to refuse a change made over
        /// a newer one (409). Administrators only.
        /// </summary>
        [HttpPost("products/{productId:guid}/logs/makeType")]
        [ProducesResponseType(typeof(ProductLogsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult MakeLogProductType(Guid productId, [FromBody] MakeLogProductTypeRequestDto request) =>
            _service.MakeProductType(productId, request, User).ToActionResult();

        /// <summary>
        /// The product's module table (#2118) with the state of each module: its kinds in the product's type, what the server
        /// composed for the folder's platform and what each host reports, and the kinds a module declared on its reported row (read-only; read unless the type has a kind of the same name in the module).
        /// containers: the containers of the product's modules as stored (server 3.46.18); containerModules (server 3.46.19): each
        /// module that reads containers with its containers, its state and its container category as its one kind. Administrators only.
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
        /// Windows folder). A module is read through the kinds its product type names for it. A row added for a module that
        /// reports from named hosts is read by those hosts (readOnHosts of the answer of GET, server 3.46.21), any other on
        /// every host; the server decides it when the row is added. containers (server 3.46.18):
        /// the containers of the product's modules, each a module, a container name and prefix (every container whose name
        /// starts with it; default: that name only); one container is read for one module (the same name twice, or a prefix
        /// covering another entry's name, is refused, 422); enteredAt is the server's; left out, they are kept; an empty list
        /// removes every one. Read from server 3.46.19 through the module's container category in the product's type, by Linux agents from 0.18.18 (older agents get the configuration without them). Pass expectedRevision (of the product's log model, from GET) to
        /// refuse a change made over a newer one (409). Administrators only.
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
        /// the keys that fetched it since the server started, and the version each host reports as applied or refused; and,
        /// in shippingHosts, every host that ships the product, also through another product's agent, in plain words (#2118
        /// part 6d). The write logins are not shown. Administrators only.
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
        /// The sensors from logs of a product (#2041): the streams found in its logs (posted under
        /// .logs/&lt;module&gt;/&lt;kind&gt;), and the jobs that read them, one per storage class and tenant: the end of the
        /// last window each posted, its last error and next attempt. Administrators only.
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
        /// Releases the log names a deleted product left: another product may take them afterwards. The next product that
        /// takes a name can read the old product's log lines until their retention ends. Administrators only.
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
        /// days, its disk cap, its tenants with their stream fields and its name field. These are the settings: the store is not
        /// asked. No address, login or secret. Administrators only.
        /// </summary>
        [HttpGet("logs/store")]
        [ProducesResponseType(typeof(LogStoreDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ManagementApiErrorDto), StatusCodes.Status500InternalServerError)]
        public IActionResult GetLogStore() => _service.GetStore(User).ToActionResult();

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
        /// Creates a product type (a template) with a name and a description. The name always ends with " template" (server
        /// 3.46.23), after letters of any alphabet, digits, spaces and - _ . , ( ), up to 64 characters in all; types named
        /// before keep their names. Administrators only.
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
        /// file mask under the module's folder naming .log or .csv files; the parsing it chose by name; readsFrom: files, the
        /// default, or container, server 3.46.18: the module's containers each product names, no mask, at most one per
        /// module, listed after its file kinds, read from server 3.46.19), and the parsings (a
        /// name, the start of a record, VRL). The VRL is checked against the agents' deny-list; whether it compiles is
        /// checked by each host. A module's folder (server 3.46.23) is inside the one the module reports, never absolute; left
        /// out, the module keeps the folder it has, an empty text removes it. switchedOffKinds (#2118 part 5e): the kinds the
        /// modules declare that are read on no product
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
