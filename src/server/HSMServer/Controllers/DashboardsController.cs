using HSMServer.Attributes;
using HSMServer.Authentication;
using HSMServer.Dashboards;
using HSMServer.Folders;
using HSMServer.Model.Dashboards;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HSMServer.DTOs.Sources;
using HSMServer.JsonConverters;
using NLog.Targets;

namespace HSMServer.Controllers
{
    // #2212: a dashboard is a process-wide object with sources of every product, so an id found in
    // the storage says nothing about the caller. Two rules, as everywhere in the web UI:
    // - CHANGE is the admins' alone: every mutating action carries [AuthorizeIsAdmin], which the
    //   page's controls always assumed.
    // - READ is open to every signed-in user, but only through the Visible lookups below and the
    //   view models built for the viewer: a dashboard, a panel or a source of a product the user has
    //   no role on is answered exactly like an unknown one, and the feeds carry the visible sources
    //   only. The rule itself is DashboardAccess.
    public class DashboardsController : BaseController
    {
        public static readonly JsonSerializerOptions SerializerOptions = new ()
        {
            Converters = { new VersionSourceConverter() },
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        
        private readonly IDashboardManager _dashboards;
        private readonly IFolderManager _folders;


        public DashboardsController(IDashboardManager dashboardManager, IUserManager userManager, IFolderManager folderManager) : base(userManager)
        {
            _dashboards = dashboardManager;
            _folders = folderManager;
        }


        [HttpGet("Dashboards")]
        public IActionResult Index()
        {
            var viewer = CurrentUser;

            return View(_dashboards.GetValues().Where(d => d.IsVisibleTo(viewer))
                .Select(d => new DashboardViewModel(d, GetAvailableFolders(), viewer).AttachUser(_userManager)).ToList());
        }


        #region Dashboards

        [HttpGet]
        [AuthorizeIsAdmin]
        public async Task<IActionResult> CreateDashboard()
        {
            await _dashboards.TryAdd(DashboardViewModel.ToDashboardAdd(CurrentUser), out var dashboard);

            return RedirectToAction(nameof(EditDashboard), new { dashboardId = dashboard.Id, isModify = true });
        }

        [HttpGet("Dashboards/{dashboardId:guid}")]
        public async Task<IActionResult> EditDashboard(Guid dashboardId, bool isModify = false)
        {
            if (TryGetVisibleBoard(dashboardId, out var dashboard))
            {
                // The edit mode is the admins': for anyone else the link that carries isModify=true opens the page for reading.
                var vm = new DashboardViewModel(dashboard, GetAvailableFolders(), CurrentUser, isModify && CurrentUser.IsAdmin);

                return View(nameof(EditDashboard), await vm.InitDashboardData());
            }

            // To the list, as for an unknown id. By action, not by a relative "Dashboards": from
            // /Dashboards/{id} the browser would resolve that to /Dashboards/Dashboards, which is no route.
            return RedirectToAction(nameof(Index));
        }

        [HttpPost("Dashboards/{dashboardId:guid?}")]
        [AuthorizeIsAdmin]
        public async Task<IActionResult> EditDashboard([FromBody] EditDashBoardViewModel editDashboard, Guid dashboardId)
        {
            if (editDashboard is null)
                return BadRequest();

            if (string.IsNullOrEmpty(editDashboard.Name) || string.IsNullOrWhiteSpace(editDashboard.Name))
                return BadRequest("Invalid name");

            if (editDashboard.Name.Length > 30)
                return BadRequest("Name length is grater than 30 characters");

            if (editDashboard.Description.Length > 250)
                return BadRequest("Description length is greater than 100 characters");

            var isReload = false;

            if (TryGetBoard(dashboardId, out var dashboard))
            {
                isReload = dashboard.DataPeriod != editDashboard.FromPeriod;

                dashboard.Update(editDashboard.ToUpdate());

                foreach (var (id, settings) in editDashboard.Panels)
                {
                    if (dashboard.Panels.TryGetValue(id, out var panel))
                        panel.Update(settings.ToUpdate(panel.Id));
                }
            }

            await _dashboards.TryUpdate(dashboard);

            return Ok(new
            {
                reload = isReload,
            });
        }

        [HttpDelete("Dashboards/{dashboardId:guid}")]
        [AuthorizeIsAdmin]
        public Task RemoveDashboard(Guid dashboardId) => _dashboards.TryRemove(new(dashboardId, CurrentInitiator));

        #endregion

        #region Panels

        [HttpGet]
        [AuthorizeIsAdmin]
        public async Task<IActionResult> GetPanel(Guid dashboardId)
        {
            if (TryGetBoard(dashboardId, out var dashboard))
            {
                var newPanel = new Panel(dashboard);

                if (dashboard.TryAddPanel(newPanel))
                {
                    var vm = new PanelViewModel(newPanel, dashboard.Id, GetAvailableFolders(), CurrentUser);

                    return PartialView("_Panel", await vm.InitPanelData());
                }
            }

            return await EditDashboard(dashboardId);
        }

        [HttpGet("Dashboards/{dashboardId:guid}/{panelId:guid}/Switch")]
        public async Task<IActionResult> GetPanel(Guid dashboardId, Guid panelId)
        {
            if (TryGetVisiblePanel(dashboardId, panelId, out var panel) && TryGetBoard(dashboardId, out var board))
            {
                var vm = new PanelViewModel(panel, dashboardId, GetAvailableFolders(), CurrentUser);
                
                return PartialView("_Panel", await vm.InitPanelData(DateTime.UtcNow - board.DataPeriod));
            }

            return BadRequest();
        }
        
        [ApiExplorerSettings(IgnoreApi = true)]
        [Route("Dashboards/{dashboardId:guid}/{panelId:guid}")]
        [AuthorizeIsAdmin]
        public async Task<IActionResult> AddDashboardPanel(Guid dashboardId, Guid panelId)
        {
            if (TryGetPanel(dashboardId, panelId, out var panel))
            {
                var vm = new PanelViewModel(panel, dashboardId, GetAvailableFolders(), CurrentUser);

                return View("AddDashboardPanel", await vm.InitPanelData());
            }

            return RedirectToAction(nameof(Index));
        }
        
        [HttpPut("Dashboards/{dashboardId:guid}/{panelId:guid}/DeleteSources")]
        [AuthorizeIsAdmin]
        public async Task<IActionResult> DeleteSources(Guid dashboardId, Guid panelId, [FromBody] DeleteSourcesDto deleteSourcesDto)
        {
            if (TryGetPanel(dashboardId, panelId, out var panel))
                foreach (var id in deleteSourcesDto.Ids)
                    panel.TryRemoveSource(id);
            
            return Ok();
        }

        [HttpDelete("Dashboards/{dashboardId:guid}/{panelId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult RemovePanel(Guid dashboardId, Guid panelId)
        {
            return TryGetBoard(dashboardId, out var dashboard) && dashboard.TryRemovePanel(panelId) ? Ok() : NotFound();
        }

        [HttpPost("Dashboards/{dashboardId:guid}/{panelId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult SaveDashboardPanel(Guid dashboardId, Guid panelId, PanelViewModel model)
        {
            if (string.IsNullOrEmpty(model.Name) || string.IsNullOrWhiteSpace(model.Name))
                return BadRequest("Invalid Name");

            if (model.Name.Length > 30)
                return BadRequest("Name length is grater than 30 characters");

            if (model.Description?.Length > 250)
                return BadRequest("Description length is greater than 100 characters");

            if (TryGetPanel(dashboardId, panelId, out var panel))
                panel.NotifyUpdate(new PanelUpdate(panel.Id)
                {
                    Name = model.Name,
                    Description = model.Description ?? string.Empty,
                    ShowProduct = model.ShowProduct,
                    ShowProperties = model.ShowProperties,
                    IsAggregateValues = model.AggregateValues,

                    AutoScale = model.YRange.AutoScale,
                    MaxY = model.YRange.MaxValue,
                    MinY = model.YRange.MinValue,
                });

            return Ok(dashboardId);
        }

        [HttpPut("Dashboards/{dashboardId:guid}/Relayout")]
        [AuthorizeIsAdmin]
        public IActionResult Relayout(Guid dashboardId, [FromQuery] int width)
        {
            return TryGetBoard(dashboardId, out var dashboard) && dashboard.AutofitPanels(width) ? Ok("Successfully relayout") : BadRequest("Couldn't relayout");
        }

        [HttpGet("Dashboards/{dashboardId:guid}/PanelUpdate/{panelId:guid}")]
        public ActionResult<object> GetPanelUpdates(Guid dashboardId, Guid panelId)
        {
            if (TryGetVisiblePanel(dashboardId, panelId, out var panel))
            {
                var updates = panel.VisibleSources(CurrentUser)
                    .Select(source => new
                    {
                        id = source.Id,
                        update = source.Source.GetSourceUpdates()
                    });

                return updates.ToList();
            }

            return _emptyResult;
        }

        [HttpPut("Dashboards/{dashboardId:guid}/{panelId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult UpdatePanelSettings([FromBody] PanelUpdateDto panelUpdate, Guid dashboardId, Guid panelId)
        {
            if (panelUpdate is not null && TryGetPanel(dashboardId, panelId, out var panel))
            {
                panel.NotifyUpdate(panelUpdate.ToUpdate(panelId));

                return Ok("Successfully updated");
            }

            return BadRequest("Couldn't update panel");
        }
        
        #endregion

        #region Sources

        [HttpGet("Dashboards/{dashboardId:guid}/SourceUpdate/{panelId:guid}/{sourceId:guid}")]
        public IActionResult Source(Guid dashboardId, Guid panelId, Guid sourceId)
        {
            return TryGetVisibleSource(dashboardId, panelId, sourceId, out var source) ? Json(source.Source.GetSourceUpdates()) : _emptyResult;
        }

        [HttpGet("Dashboards/{dashboardId:guid}/{panelId:guid}/{sensorId:guid}")]
        [AuthorizeIsAdmin]
        public async Task<IActionResult> GetSource(Guid sensorId, Guid dashboardId, Guid panelId, bool showProduct)
        {
            var error = string.Empty;

            if (TryGetPanel(dashboardId, panelId, out var panel) && panel.TryAddSource(sensorId, out var datasource, out error))
            {
                var response = await datasource.Source.Initialize();
                
                return Json(new DatasourceViewModel(response, datasource, showProduct), SerializerOptions);
            }
            return Json(new
            {
                error
            });
        }

        [HttpPut("Dashboards/{dashboardId:guid}/{panelId:guid}/{sourceId:guid}")]
        [AuthorizeIsAdmin]
        public async Task<IActionResult> UpdateSource([FromBody] PanelSourceUpdate update, Guid dashboardId, Guid panelId, Guid sourceId)
        {
            if (TryGetPanel(dashboardId, panelId, out var panel) && panel.Sources.TryGetValue(sourceId, out var source))
            {
                var oldProperty = source.Property;

                source.NotifyUpdate(update with
                {
                    AggregateValues = panel.AggregateValues,
                    YRange = panel.YRange
                });

                if (source.Property != oldProperty)
                {
                    var response = await source.Source.Initialize();
                    return Json(new DatasourceViewModel(response, source, panel.ShowProduct));
                }

                return Ok();
            }

            return NotFound("No such source");
        }

        [HttpDelete("Dashboards/{dashboardId:guid}/{panelId:guid}/{sensorId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult DeleteSource(Guid dashboardId, Guid panelId, Guid sensorId)
        {
            return TryGetPanel(dashboardId, panelId, out var panel) && panel.TryRemoveSource(sensorId) ? Ok() : NotFound("No source found to delete");
        }

        // The form of a source in the panel's editor, which is the admins'. It renders what the client
        // posts, and one thing more: the name of the folder whose id the client posts.
        [HttpPost]
        [AuthorizeIsAdmin]
        public IActionResult GetSourceSettings([FromBody] DatasourceViewModel datasource) => PartialView("_SourceSettings", datasource);

        #endregion

        #region Templates

        [HttpPost("Dashboards/{dashboardId:guid}/{panelId:guid}/AddTemplate")]
        [AuthorizeIsAdmin]
        public IActionResult AddTemplate(Guid dashboardId, Guid panelId)
        {
            if (TryGetPanel(dashboardId, panelId, out var panel))
            {
                panel.TryAddSubscription(out var subscription);

                return PartialView("_TemplateSettings", new TemplateViewModel(subscription, GetAvailableFolders()));
            }

            return NotFound("No such panel");
        }

        [HttpPost("Dashboards/{dashboardId:guid}/{panelId:guid}/UpdateTemplate")]
        [AuthorizeIsAdmin]
        public IActionResult UpdateTemplate(Guid dashboardId, Guid panelId, TemplateViewModel template)
        {
            if (TryGetPanel(dashboardId, panelId, out var panel) && panel.Subscriptions.TryGetValue(template.Id, out var subscription))
            {
                subscription.NotifyUpdate(template.ToUpdate());

                return Ok(subscription.Id);
            }

            return NotFound("No such template to update");
        }

        [HttpPost("Dashboards/{dashboardId:guid}/{panelId:guid}/DeleteTemplate/{templateId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult DeleteTemplate(Guid dashboardId, Guid panelId, Guid templateId)
        {
            if (TryGetPanel(dashboardId, panelId, out var panel))
                panel.TryRemoveSubscription(templateId);

            return Ok();
        }


        [HttpPost("Dashboards/{dashboardId:guid}/{panelId:guid}/ApplyTemplate/{templateId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult ApplyTemplate(Guid dashboardId, Guid panelId, Guid templateId) =>
            TryGetPanel(dashboardId, panelId, out var panel) && panel.TryStartScan(templateId)
                ? Ok()
                : NotFound("No such template to apply");

        [HttpPost("Dashboards/{dashboardId:guid}/{panelId:guid}/GetResultOfApplying/{templateId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult GetResultOfApplying(Guid dashboardId, Guid panelId, Guid templateId) =>
            TryGetSubscription(dashboardId, panelId, templateId, out var sub)
                ? new JsonResult(sub.ScannedTask?.GetResult())
                : NotFound("No such panel or tempalte");

        [HttpPost("Dashboards/{dashboardId:guid}/{panelId:guid}/CancelApplying/{templateId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult CancelApplying(Guid dashboardId, Guid panelId, Guid templateId)
        {
            if (TryGetSubscription(dashboardId, panelId, templateId, out var sub))
            {
                sub.ScannedTask?.Cancel();
                return Ok();
            }

            return NotFound("No such panel or tempalte");
        }

        [HttpPost("Dashboards/{dashboardId:guid}/{panelId:guid}/ApplySources/{templateId:guid}")]
        [AuthorizeIsAdmin]
        public IActionResult ApplySources(Guid dashboardId, Guid panelId, Guid templateId) =>
            TryGetPanel(dashboardId, panelId, out var panel) && panel.TryApplyScanResults(templateId, out var error)
                ? Ok(error)
                : NotFound("No such panel");

        #endregion

        // ---- what the user may see: the lookups of the reading actions. An entity of a product the
        // user has no role on is "not found" here, exactly like an unknown id.

        private bool TryGetVisibleBoard(Guid id, out Dashboard board) =>
            TryGetBoard(id, out board) && board.IsVisibleTo(CurrentUser);

        private bool TryGetVisiblePanel(Guid boardId, Guid id, out Panel panel) =>
            TryGetPanel(boardId, id, out panel) && panel.IsVisibleTo(CurrentUser);

        private bool TryGetVisibleSource(Guid boardId, Guid panelId, Guid sourceId, out PanelDatasource source) =>
            TryGetSource(boardId, panelId, sourceId, out source) && source.IsVisibleTo(CurrentUser);

        // ---- the storage as it is: for the admins' actions only, which see every product.

        private bool TryGetBoard(Guid id, out Dashboard board) => _dashboards.TryGetValue(id, out board);

        private bool TryGetPanel(Guid boardId, Guid id, out Panel panel)
        {
            panel = null;

            return TryGetBoard(boardId, out var board) && board.Panels.TryGetValue(id, out panel);
        }

        private bool TryGetSource(Guid boardId, Guid panelId, Guid sourceId, out PanelDatasource source)
        {
            source = null;

            return TryGetPanel(boardId, panelId, out var panel) && panel.Sources.TryGetValue(sourceId, out source);
        }

        private bool TryGetSubscription(Guid boardId, Guid panelId, Guid subscriptionId, out PanelSubscription subscription)
        {
            subscription = null;

            return TryGetPanel(boardId, panelId, out var panel) && panel.Subscriptions.TryGetValue(subscriptionId, out subscription);
        }


        private Dictionary<Guid, string> GetAvailableFolders() => _folders.GetValues().ToDictionary(k => k.Id, v => v.Name);
    }
}