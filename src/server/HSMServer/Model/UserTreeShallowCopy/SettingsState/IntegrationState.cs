namespace HSMServer.Model.UserTreeShallowCopy
{
    public sealed class IntegrationState
    {
        public bool IsAllEnabled { get; private set; } = true;


        public void CalculateState(SensorShallowModel sensor)
        {
            // A table sensor cannot take Grafana (#2156): it does not keep its node from showing it as on.
            if (sensor.IsTableSensor)
                return;

            ChangeEnableState(sensor.IsGrafanaEnabled);
        }

        public void CalculateState(IntegrationState state)
        {
            ChangeEnableState(state.IsAllEnabled);
        }

        private void ChangeEnableState(bool isEnabled) =>
            IsAllEnabled &= isEnabled;
    }
}
