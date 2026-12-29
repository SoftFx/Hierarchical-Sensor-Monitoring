using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Attributes;
using HSMServer.Authentication;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.ChangeSets;
using HSMServer.Model.ManagementApi.ProductLogs;
using HSMServer.Model.ProductLogsPage;
using Microsoft.AspNetCore.Mvc;

namespace HSMServer.Controllers
{
    /// <summary>
    /// The product logs administration page (#2043): one page with tabs (products, names, product types, hosts) and the
    /// JSON actions it calls. Administrators only, twice: <see cref="AuthorizeIsAdminAttribute"/> here and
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


        // === The page (#2118, mockup v4, owner 2026-12-17): the products grid and the templates; the actions below are the former tabs' ===

        [HttpGet]
        public IActionResult Grid([FromServices] ProductLogsTemplatesService page) => page.GetGrid(Access).ToActionResult();

        [HttpGet]
        public IActionResult Details(Guid productId, [FromServices] ProductLogsTemplatesService page) => page.GetDetails(productId, Access).ToActionResult();

        // What the log store says (errors, last lines): asked for after the grid or Details is shown, never before.
        [HttpGet]
        public async Task<IActionResult> Activity(Guid? productId, [FromServices] ProductLogsTemplatesService page, CancellationToken token) =>
            (await page.GetActivityAsync(productId, Access, token)).ToActionResult();

        [HttpGet]
        public IActionResult Template(string name, Guid? productId, [FromServices] ProductLogsTemplatesService page) => page.GetTemplate(name, productId, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SetProductTemplate(Guid productId, [FromBody] SetLogProductTemplateRequest request, [FromServices] ProductLogsTemplatesService page) =>
            page.SetProductTemplate(productId, request, ChangeSetRecorder.InitiatorOf(CurrentUser, _userManager), Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult CreateTemplate([FromBody] CreateLogTemplateRequest request, [FromServices] ProductLogsTemplatesService page) =>
            page.CreateTemplate(request, ChangeSetRecorder.InitiatorOf(CurrentUser, _userManager), Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult SaveTemplateModule(string name, [FromBody] SaveLogTemplateModuleRequest request, [FromServices] ProductLogsTemplatesService page) =>
            page.SaveModule(name, request, ChangeSetRecorder.InitiatorOf(CurrentUser, _userManager), Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult RemoveTemplateModule(string name, [FromBody] RemoveLogTemplateModuleRequest request, [FromServices] ProductLogsTemplatesService page) =>
            page.RemoveModule(name, request, ChangeSetRecorder.InitiatorOf(CurrentUser, _userManager), Access).ToActionResult();


        // The key an agent of another product gets this product's log settings with: made at the first request.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult LogKey(Guid productId, [FromServices] ProductLogKeyService keys) =>
            keys.GetOrCreate(productId, CurrentUser.Id, ChangeSetRecorder.InitiatorOf(CurrentUser, _userManager), Access).ToActionResult();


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
        public IActionResult Store() => _service.GetStore(CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult AllHosts(Guid? productId = null, string platform = null, string state = null, int? offset = null, int? limit = null) =>
            _service.GetLogHosts(productId, platform, state, offset, limit, CurrentUser, Access).ToActionResult();

        [HttpGet]
        public IActionResult MaskingRules() => _service.GetMaskingRules(CurrentUser, Access).ToActionResult();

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
        public IActionResult MoveSourcesToType(Guid productId, [FromBody] MoveProductLogSourcesToTypeRequestDto request) =>
            _service.MoveSourcesToType(productId, request, CurrentUser, Access).ToActionResult();

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult MakeProductType(Guid productId, [FromBody] MakeLogProductTypeRequestDto request) =>
            _service.MakeProductType(productId, request, CurrentUser, Access).ToActionResult();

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
    }
}
