using HSMServer.Extensions;
using HSMServer.Model.Authentication;
using HSMServer.Model.TreeViewModel;

namespace HSMServer.Model.UserTreeShallowCopy
{
    public abstract class BaseNodeShallowModel<T> : BaseShallowModel<T> where T : NodeViewModel
    {
        protected bool? _mutedValue;


        public override bool CurUserIsManager { get; }

        public BaseShallowModel Parent { get; internal set; }

        public bool IsMutedState => _mutedValue ?? false;

        // A table sensor (#2156): the tree's menu offers it neither "Edit last value" nor "Enable Grafana".
        public virtual bool IsTableSensor => false;


        protected BaseNodeShallowModel(T data, User user) : base(data)
        {
            CurUserIsManager = user.IsManager(data.RootProduct.Id);
        }


        public override string ToJSTree() =>
        $$"""
        {
            "title": {{System.Text.Json.JsonSerializer.Serialize(Data.Title)}},
            "icon": "{{(Data.HasData ? Data.Status.ToIcon() : NodeExtensions.GetEmptySensorIcon())}}",
            "time": "{{Data.UpdateTime.Ticks}}",
            "isManager": "{{CurUserIsManager}}",
            "isGrafanaEnabled": "{{IsGrafanaEnabled}}",
            "isMutedState": "{{_mutedValue}}",
            "isTableSensor": "{{IsTableSensor}}"
        }
        """;
    }
}