using HSMServer.Authentication;
using HSMServer.TablePages;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Threading.Tasks;

namespace HSMServer.Controllers
{
    /// <summary>
    /// The rows of a table sensor for the web UI (#1847): its chart, a page of its rows and the download of a range.
    /// Signed in by cookie; access, limits and answers are <see cref="TablePageService"/>'s. Every action only reads, so
    /// none takes an antiforgery token, like the other chart reads of the UI (<c>SensorHistoryController.ChartHistory</c>,
    /// <c>NodeChartHistory</c>).
    /// </summary>
    [Authorize]
    public sealed class TableSensorsController : BaseController
    {
        private readonly TablePageService _pages;


        public TableSensorsController(IUserManager userManager, TablePageService pages) : base(userManager)
        {
            _pages = pages;
        }


        /// <summary>POST /TableSensors/Chart: the chart of a range of one table sensor. Its body is a few hundred bytes.</summary>
        [HttpPost]
        [RequestSizeLimit(TablePageService.MaxChartBodyBytes)]
        public Task<IActionResult> Chart([FromBody] TableChartRequest request) =>
            _pages.ChartAsync(HttpContext, CurrentUser, request, ModelState.IsValid);

        /// <summary>POST /TableSensors/Rows: one page of the rows of a range, newest first, for the rows view of the page.</summary>
        [HttpPost]
        [RequestSizeLimit(TablePageService.MaxChartBodyBytes)]
        public Task<IActionResult> Rows([FromBody] TableRowsRequest request) =>
            _pages.RowsAsync(HttpContext, CurrentUser, request, ModelState.IsValid);

        /// <summary>GET /TableSensors/Download?id=&amp;from=&amp;to=: the rows of a range as CSV.</summary>
        [HttpGet]
        public Task<IActionResult> Download([FromQuery] string id, [FromQuery] DateTime? from, [FromQuery] DateTime? to) =>
            _pages.DownloadAsync(HttpContext, CurrentUser, id, from, to, ModelState.IsValid);
    }
}
