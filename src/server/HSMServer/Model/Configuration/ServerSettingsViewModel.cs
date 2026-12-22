using HSMServer.ServerConfiguration;
using System.ComponentModel.DataAnnotations;

namespace HSMServer.Model.Configuration
{
    public class ServerSettingsViewModel
    {
        [Display(Name = "Name")]
        public string CertificateName { get; set; }

        [Display(Name = "Key")]
        public string CertificateKey { get; set; }


        [Display(Name = "Port")]
        public int Port { get; set; }

        [Display(Name = "VictoriaLogs address")]
        public string LogsAddress { get; set; }

        // The field is shown only while the bundled log store is on: in the other modes the links are not made.
        public bool ShowLogsAddress { get; set; }


        public ServerSettingsViewModel() { }

        public ServerSettingsViewModel(IServerConfig config)
        {
            CertificateName = config.ServerCertificate.Name;
            CertificateKey = config.ServerCertificate.Key;

            Port = config.Kestrel.Port;

            LogsAddress = config.LogsUi.Address;
            ShowLogsAddress = config.LogStore?.Options.Mode == HSMServer.Core.LogStore.LogStoreMode.Bundled;
        }
    }
}
