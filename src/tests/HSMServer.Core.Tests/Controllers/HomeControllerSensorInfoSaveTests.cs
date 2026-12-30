using System;
using System.Linq;
using System.Threading.Tasks;
using HSMCommon.TaskResult;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMCommon.Model;
using HSMServer.Model.ViewModel;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;
using TimeInterval = HSMServer.Model.TimeInterval;
using TimeIntervalViewModel = HSMServer.Model.TimeIntervalViewModel;

namespace HSMServer.Core.Tests.Controllers
{
    // The sensor form's Save (HomeController.UpdateSensorInfo, #2155): a table sensor's settings
    // are saved, and a refused save answers the form with the reason instead of crashing the view.
    public sealed class HomeControllerSensorInfoSaveTests
    {
        [Fact]
        public async Task TableSensor_SaveWritesItsSettings()
        {
            var tree = new WebAccessFixture();
            var table = tree.AddOwnTableSensor("quotes");

            var result = await tree.Home(tree.Manager).UpdateSensorInfo(Posted(tree, table.Id, TimeInterval.FiveYears));

            var settings = Assert.Single(SensorUpdates(tree), u => u.Description is not null);
            Assert.Equal(table.Id, settings.Id);
            Assert.Equal("changed", settings.Description);
            var fiveYears = new TimeIntervalViewModel { Interval = TimeInterval.FiveYears }.ToModel();
            Assert.Equal((fiveYears.Interval, fiveYears.Ticks), (settings.KeepHistory.Interval, settings.KeepHistory.Ticks));

            // No policy list rides to the cache for a sensor that has no alerts.
            Assert.DoesNotContain(SensorUpdates(tree), u => u.Policies is not null || u.TTLPolicies is not null);

            var (model, state) = Rendered(result, tree);
            Assert.True(state.IsValid);
            Assert.Equal(SensorType.Table, model.SensorType);
        }

        [Fact]
        public async Task RefusedPolicyLists_AnswerTheFormWithTheReason()
        {
            var tree = new WebAccessFixture();
            tree.Cache.Setup(c => c.UpdateSensorAsync(It.Is<SensorUpdate>(u => u.Policies != null)))
                .ReturnsAsync(TaskResult.FromError("policies refused"));

            var home = tree.Home(tree.Manager);
            var result = await home.UpdateSensorInfo(Posted(tree, tree.Cpu.Id, TimeInterval.FiveYears));

            // The settings are not written when the lists are refused.
            Assert.DoesNotContain(SensorUpdates(tree), u => u.Description is not null);

            var (model, _) = Rendered(result, tree);
            Assert.Equal(SensorType.Integer, model.SensorType);
            Assert.Contains("policies refused", ModelOnlyErrors(home));
        }

        [Fact]
        public async Task RefusedSettings_AnswerTheFormWithTheReason()
        {
            var tree = new WebAccessFixture();
            tree.Cache.Setup(c => c.UpdateSensorAsync(It.Is<SensorUpdate>(u => u.Description != null)))
                .ReturnsAsync(TaskResult.FromError("settings refused"));

            var home = tree.Home(tree.Manager);
            var result = await home.UpdateSensorInfo(Posted(tree, tree.Cpu.Id, TimeInterval.FiveYears));

            Rendered(result, tree);
            Assert.Contains("settings refused", ModelOnlyErrors(home));
        }


        // What the browser posts: the form's fields only. A table sensor's form has no alerts
        // block, so no list is collected; the model binder leaves every view-only member unset.
        private static SensorInfoViewModel Posted(WebAccessFixture tree, Guid sensorId, TimeInterval keepHistory)
        {
            var live = new SensorInfoViewModel(tree.Tree.Sensors[sensorId]);

            return new SensorInfoViewModel
            {
                EncodedId = live.EncodedId,
                Description = "changed",
                ExpectedUpdateInterval = live.ExpectedUpdateInterval,
                SavedHistoryPeriod = new TimeIntervalViewModel { Interval = keepHistory },
                SelfDestroyPeriod = live.SelfDestroyPeriod,
            };
        }

        // The answer is the _MetaInfo partial with a model the view can render: the view builds
        // the alert icons from it first (Views/Home/_MetaInfo.cshtml), which threw on the
        // submitted model of a refused save.
        private static (SensorInfoViewModel Model, Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary State) Rendered(
            IActionResult result, WebAccessFixture tree)
        {
            var partial = Assert.IsType<PartialViewResult>(result);
            Assert.Equal("_MetaInfo", partial.ViewName);

            var model = Assert.IsType<SensorInfoViewModel>(partial.Model);
            Assert.NotNull(model.Header);
            Assert.NotNull(new AlertIconsViewModel(model.AlertIcons, true).VisibleIcons);

            return (model, partial.ViewData.ModelState);
        }

        private static string[] ModelOnlyErrors(Controller home) =>
            home.ModelState.TryGetValue(string.Empty, out var entry)
                ? entry.Errors.Select(e => e.ErrorMessage).ToArray()
                : [];

        private static SensorUpdate[] SensorUpdates(WebAccessFixture tree) =>
            tree.Cache.Invocations
                .Where(i => i.Method.Name == nameof(ITreeValuesCache.UpdateSensorAsync))
                .Select(i => (SensorUpdate)i.Arguments[0])
                .ToArray();
    }
}
