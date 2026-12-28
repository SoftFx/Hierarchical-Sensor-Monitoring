using HSMCommon.Collections;
using HSMCommon.Model;
using HSMServer.Core.Model;
using HSMServer.Dashboards;
using HSMServer.Model.Authentication;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;


namespace HSMServer.Model.Dashboards;

public sealed class PanelViewModel
{
    private const string DefaultName = "New Panel";

    public CDict<DatasourceViewModel> Sources { get; }

    public CDict<TemplateViewModel> Templates { get; }


    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid DashboardId { get; set; }


    [Display(Name = "Panel:")]
    public string Name { get; set; }

    [Display(Name = "Show product names")]
    public bool ShowProduct { get; set; }
    
    [Display(Name = "Show properties")]
    public bool ShowProperties { get; set; }

    public string Description { get; set; }

    [Display(Name = "Aggregate values")]
    public bool AggregateValues { get; set; }


    public SensorType? MainSensorType { get; set; }

    public Unit? MainUnit { get; set; }


    public DateTime LastUpdate { get; set; } = DateTime.MinValue;

    public PanelRangeSettings YRange { get; set; }

    public PanelSettings Settings { get; set; }


    public PanelViewModel() { }

        /// <param name="viewer">The signed-in user the model is built for: it carries the sources of the products they may see, and nothing else (#2212).</param>
        public PanelViewModel(Panel panel, Guid dashboardId, Dictionary<Guid, string> availableFolders, User viewer)
        {
            MainSensorType = panel.MainSensorType;
            Name = panel.Name ?? DefaultName;
            Description = panel.Description;
            ShowProduct = panel.ShowProduct;
            ShowProperties = panel.ShowProperties;
            AggregateValues = panel.AggregateValues;
            Id = panel.Id;
            DashboardId = dashboardId;

            Settings = panel.Settings;
            YRange = panel.YRange;

            Sources = new CDict<DatasourceViewModel>(panel.VisibleSources(viewer).ToDictionary(source => source.Id, BuildSourceViewModel));

            // The templates belong to the panel's editor, which is the admins' alone: a model built for anyone else carries none.
            var isAdmin = viewer?.IsAdmin == true;

            Templates = new CDict<TemplateViewModel>(isAdmin
                ? panel.Subscriptions.ToDictionary(y => y.Value.Id, x => new TemplateViewModel(x.Value, availableFolders))
                : new Dictionary<Guid, TemplateViewModel>());

            DatasourceViewModel BuildSourceViewModel(PanelDatasource source)
        {
            if (source.Sensor.LastUpdate > LastUpdate)
                LastUpdate = source.Sensor.LastUpdate;

            return new DatasourceViewModel(source, ShowProduct);
        }
    }


    public async Task<PanelViewModel> InitPanelData(DateTime? from = null)
    {
        await Task.WhenAll(Sources.Values.Select(t => t.LoadDataFrom(Settings.IsSingleMode ? null : from)));

        return this;
    }
}