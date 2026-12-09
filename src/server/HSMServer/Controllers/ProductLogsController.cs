using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Attributes;
using HSMServer.Authentication;
using HSMServer.Filters;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.ProductLogs;
using HSMServer.Model.ProductLogsPage;
using Microsoft.AspNetCore.Mvc;

namespace HSMServer.Controllers
{
    /// <summary>
    /// The product logs administration page (#2043): one page with tabs (products, names, product types, store, hosts,
    /// deletion) and the JSON actions it calls. Administrators only, twice: <see cref="AuthorizeIsAdminAttribute"/> here and
    /// the service's cookie seam (<see cref="CookieAdminAccess"/>), which reads the user's role on every call.
    /// </summary>
    // Thin on purpose (rule 4): every action is one call of ProductLogsAdministrationService, the one the REST controller
    // and the MCP tools call, and answers its envelope the way REST does (ToActionResult), so a 409 or a 422 carries the
    // same code and keys. The cookie authenticates these actions, so every one that is not a GET checks the antiforgery
    // token (the RequestVerificationToken header); there are no changing GETs. A test pins both.
    [AuthorizeIsAdmin]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class ProductLogsController : BaseController
    {
        private readonly ProductLogsAdministrationService _service;


        public ProductLogsController(IUserManager userManager, ProductLogsAdministrationService service) : base(userManager)
        {
            _service = service;
        }


        private CookieAdminAccess Access => new(CurrentUser);


        [HttpGet]
        public IActionResult Index(string tab = null, Guid? product = null, string type = null, string section = null, string platform = null, string state = null)
        {
            var products = _service.GetProducts(CurrentUser, Access);

            if (!products.Success)
                return products.ToActionResult();

            var types = _service.GetProductTypes(CurrentUser, Access);

            if (!types.Success)
                return types.ToActionResult();

            return View(new ProductLogsPageViewModel(tab, product, products.Value, [.. types.Value.Select(t => t.Name)], type, section, platform, state));
        }


        // === Reads ===

        [HttpGet]
        public IActionResult Products() => _service.GetProducts(CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult Product(Guid productId) => _service.GetProduct(productId, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult Hosts(Guid productId) => _service.GetHosts(productId, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult ProductTypes() => _service.GetProductTypes(CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult ProductType(string name) => _service.GetProductType(name, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult FolderTenant(Guid folderId) => _service.GetFolderTenant(folderId, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult Names(bool orphaned = false) => _service.GetLogNames(orphaned, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult StoreNames() => _service.GetStoreNames(CurrentUser, Access).ToActionResult();

        [HttpGet]
        public async Task<IActionResult> Store(bool hits = false, CancellationToken token = default) =>
            (await _service.GetStoreAsync(hits, CurrentUser, token, Access)).ToActionResult();

        // === Reads of the store and hosts tabs (step 8.6) ===

        [HttpGet]
        public async Task<IActionResult> Volumes(string window = null, CancellationToken token = default) =>
            (await _service.GetVolumesAsync(window, CurrentUser, token, Access)).ToActionResult();

        [HttpGet]
        public IActionResult AllHosts(Guid? productId = null, string platform = null, string state = null, int? offset = null, int? limit = null) =>
            _service.GetLogHosts(productId, platform, state, offset, limit, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult MaskingRules() => _service.GetMaskingRules(CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult ProductTypeSensors(string name) => _service.GetProductTypeSensors(name, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult ProductTypeQueries(string name) => _service.GetProductTypeQueries(name, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult ProductQueryLinks(Guid productId) => _service.GetProductQueryLinks(productId, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult HostRules(Guid productId) => _service.GetHostRules(productId, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult ProductModules(Guid productId) => _service.GetProductModules(productId, CurrentUser, Access).ToActionResult();


        // === Writes ===

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetProductType(Guid productId, [FromBody] SetProductLogTypeRequestDto request) =>
            _service.SetProductType(productId, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult AddLogName(Guid productId, [FromBody] AddLogNameRequestDto request) =>
            _service.AddLogName(productId, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult RemoveLogName(Guid productId, [FromBody] ProductLogNameRequest request) =>
            _service.RemoveLogName(productId, request?.Name, request?.Tenant, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetProductSources(Guid productId, [FromBody] SetProductLogSourcesRequestDto request) =>
            _service.SetProductSources(productId, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetProductModules(Guid productId, [FromBody] SetProductLogModulesRequestDto request) =>
            _service.SetProductModules(productId, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult RemoveReportedModuleFolder(Guid productId, [FromBody] RemoveReportedModuleFolderRequestDto request) =>
            _service.RemoveReportedModuleFolder(productId, request, CurrentUser, Access).ToActionResultNamingTheMissingPart();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetProductTypeModules(string name, [FromBody] SetLogProductTypeModulesRequestDto request) =>
            _service.SetProductTypeModules(name, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetFolderTenant(Guid folderId, [FromBody] SetFolderLogTenantRequestDto request) =>
            _service.SetFolderTenant(folderId, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult ReleaseOrphanedNames(Guid productId) =>
            _service.ReleaseOrphanedNames(productId, CurrentUser, Access).ToActionResult();


        // === Writes of the product types tab (step 8.4) ===

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult CreateProductType([FromBody] CreateLogProductTypeRequestDto request) =>
            _service.CreateProductType(request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult UpdateProductType(string name, [FromBody] UpdateLogProductTypeRequestDto request) =>
            _service.UpdateProductType(name, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult DeleteProductType(string name) =>
            _service.DeleteProductType(name, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetProductTypeSources(string name, [FromBody] SetLogProductTypeSourcesRequestDto request) =>
            _service.SetProductTypeSources(name, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetProductTypeRules(string name, [FromBody] SetLogProductTypeRulesRequestDto request) =>
            _service.SetProductTypeRules(name, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetMaskingRules([FromBody] SetLogMaskingRulesRequestDto request) =>
            _service.SetMaskingRules(request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SetProductTypeSensors(string name, [FromBody] SetLogProductTypeSensorsRequestDto request, CancellationToken token) =>
            (await _service.SetProductTypeSensorsAsync(name, request, CurrentUser, token, Access)).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SetProductTypeQueries(string name, [FromBody] SetLogProductTypeQueriesRequestDto request, CancellationToken token) =>
            (await _service.SetProductTypeQueriesAsync(name, request, CurrentUser, token, Access)).ToActionResult();


        // === Deletion by filter (step 8.7): preview, run with its token, list, stop ===

        [HttpGet]
        public async Task<IActionResult> Deletions(CancellationToken token) =>
            (await _service.GetLogDeletionsAsync(CurrentUser, token, Access)).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> PreviewDeletion([FromBody] LogDeletionRequestDto request, CancellationToken token) =>
            (await _service.PreviewLogDeletionAsync(request, CurrentUser, token, Access)).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RunDeletion([FromBody] RunLogDeletionRequestDto request, CancellationToken token) =>
            (await _service.RunLogDeletionAsync(request, CurrentUser, token, Access)).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> StopDeletion(string storageClass, string taskId, CancellationToken token) =>
            (await _service.StopLogDeletionAsync(storageClass, taskId, CurrentUser, token, Access)).ToActionResult();


        // === The rules preview (step 8.5): a read sent as a POST (the draft and the lines are its body) ===

        [HttpPost]
        [ValidateAntiForgeryToken]
        [BoundedBody(ProductLogsAdministrationService.MaxPreviewBodyBytes)]
        public async Task<IActionResult> PreviewProductTypeRules(string name, [FromBody] PreviewLogProductTypeRulesRequestDto request, CancellationToken token) =>
            (await _service.PreviewProductTypeRulesAsync(name, request, CurrentUser, token, Access)).ToActionResult();
    }
}
