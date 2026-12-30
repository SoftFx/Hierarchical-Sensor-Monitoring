using HSMServer.Attributes;
using HSMServer.BackgroundServices;
using HSMServer.Model.Configuration;
using HSMServer.Notifications;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Threading.Tasks;
using System.Threading;
using HSMServer.Sftp;
using System;
using System.IO;
using NLog;
using HSMCommon.Extensions;
using System.Text;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Journal;
using HSMServer.Core.Restore;
using HSMServer.Core.TableOfChanges;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Controllers
{
    [Authorize]
    [AuthorizeIsAdmin]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class ConfigurationController(IServerConfig config, NotificationsCenter notifications, BackupDatabaseService backupService,
        IDatabaseCore database, IRestoreService restoreService, JournalAppender journal) : Controller
    {
        private readonly TelegramBot _telegramBot = notifications.TelegramBot;
        private readonly IRestoreService _restoreService = restoreService;
        private readonly JournalAppender _journal = journal;

        protected readonly Logger _logger = LogManager.GetLogger(typeof(ConfigurationController).Name);


        public IActionResult Index() => View(new ConfigurationViewModel(config, _telegramBot.IsBotRunning, database));

        [HttpPost]
        public IActionResult SaveServerSettings(ServerSettingsViewModel settings)
        {
            // The address is only shown and saved while the bundled store is on; a form without it keeps the stored one.
            settings.ShowLogsAddress = new ServerSettingsViewModel(config).ShowLogsAddress;

            string logsError = null;
            var logsOrigin = settings.ShowLogsAddress ? LogsUiConfig.Origin(settings.LogsAddress, out logsError) : config.LogsUi.Address ?? string.Empty;

            if (settings.ShowLogsAddress && logsError is not null)
                ModelState.AddModelError(nameof(ServerSettingsViewModel.LogsAddress), logsError);
            else
            {
                // The page shows what is stored (the origin, without a trailing slash), not what was typed.
                settings.LogsAddress = logsOrigin;
                ModelState.Remove(nameof(ServerSettingsViewModel.LogsAddress));
            }

            if (ModelState.IsValid)
            {
                string changes = BuildServerChangesText(config, settings, GetUserName());
                if (string.IsNullOrEmpty(changes))
                    _logger.Warn("SaveServerSettings: no changes detected");
                else
                {
                    _logger.Info($"SaveServerSettings: {changes}");

                    config.Kestrel.Port = settings.Port;

                    config.ServerCertificate.Name = settings.CertificateName;
                    config.ServerCertificate.Key = settings.CertificateKey;

                    var logsAddress = new JournalAppender.Change("VictoriaLogs address", config.LogsUi.Address ?? string.Empty, logsOrigin);
                    config.LogsUi.Address = logsOrigin;

                    config.ResaveSettings();

                    if (logsAddress.OldValue != logsAddress.NewValue)
                        _journal.Write(LogsUiJournalEntityId, JournalKinds.ServerSettings, "Server settings update", "VictoriaLogs address",
                            InitiatorInfo.AsUser(GetUserName()), [logsAddress]);
                }
            }

            return PartialView("_Server", settings);
        }

        [HttpPost]
        public IActionResult SaveAgentSettings(AgentSettingsViewModel settings)
        {
            if (ModelState.IsValid)
            {
                var newUrl = settings.ExternalConnectionUrl?.Trim() ?? string.Empty;
                if (config.Agent.ExternalConnectionUrl != newUrl
                    || config.Agent.AllowUntrustedCertificate != settings.AllowUntrustedCertificate
                    || config.Agent.EnableTopCpuProcesses != settings.EnableTopCpuProcesses)
                {
                    _logger.Info($"SaveAgentSettings: {GetUserName()} changed Agent settings (URL '{config.Agent.ExternalConnectionUrl}' -> '{newUrl}', allowUntrustedCertificate {config.Agent.AllowUntrustedCertificate} -> {settings.AllowUntrustedCertificate}, enableTopCpuProcesses {config.Agent.EnableTopCpuProcesses} -> {settings.EnableTopCpuProcesses})");

                    config.Agent.ExternalConnectionUrl = newUrl;
                    config.Agent.AllowUntrustedCertificate = settings.AllowUntrustedCertificate;
                    config.Agent.EnableTopCpuProcesses = settings.EnableTopCpuProcesses;
                    config.ResaveSettings();
                }
            }

            return PartialView("_Agent", settings);
        }

        [HttpPost]
        public IActionResult SaveBackupSettings(BackupSettingsViewModel settings)
        {
            if (ModelState.IsValid)
            {
                string changes = BuildBackupChangesText(config.BackupDatabase, settings, GetUserName());
                if (string.IsNullOrEmpty(changes))
                    _logger.Warn("SaveBackupSettings: no changes detected");
                else
                    _logger.Info($"SaveBackupSettings: {changes}");

                config.BackupDatabase.IsEnabled = settings.IsEnabled;
                config.BackupDatabase.PeriodHours = settings.BackupPeriodHours;
                config.BackupDatabase.StoragePeriodDays = settings.BackupStoragePeriodDays;

                config.BackupDatabase.SftpConnectionConfig.IsEnabled = settings.IsSftpEnabled;
                config.BackupDatabase.SftpConnectionConfig.Address = settings.Address;
                config.BackupDatabase.SftpConnectionConfig.Port = settings.Port;
                config.BackupDatabase.SftpConnectionConfig.Username = settings.Username;
                config.BackupDatabase.SftpConnectionConfig.Password = settings.Password;
                config.BackupDatabase.SftpConnectionConfig.RootPath = settings.RootPath;

                if (settings.PrivateKey == null)
                {
                    settings.PrivateKeyFileName = config.BackupDatabase.SftpConnectionConfig.PrivateKeyFileName;
                }
                else
                {
                    using (var stream = new StreamReader(settings.PrivateKey.OpenReadStream()))
                    {
                        config.BackupDatabase.SftpConnectionConfig.PrivateKey = stream.ReadToEnd();
                    }

                    config.BackupDatabase.SftpConnectionConfig.PrivateKeyFileName = settings.PrivateKey.FileName;

                    _logger.Info($"SaveBackupSettings: SftpConnectionConfig.PrivateKey/PrivateKeyFileName were updated");
                }

                config.ResaveSettings();

            }

            return PartialView("_Backup", settings);
        }

        [HttpPost]
        public IActionResult SaveMonitoringSettings(MonitoringSettingsViewModel settings)
        {
            if (ModelState.IsValid)
            {
                string changes = BuildMonitoringChangesText(config.MonitoringOptions, settings, GetUserName());
                if (string.IsNullOrEmpty(changes))
                    _logger.Warn("SaveMonitoringSettings: no changes detected");
                else
                {
                    _logger.Info($"SaveMonitoringSettings: {changes}");

                    config.MonitoringOptions.IsMonitoringEnabled = settings.IsMonitoringEnabled;
                    config.MonitoringOptions.TopHeaviestSensorsCount = settings.TopHeaviestSensorsCount;
                    config.MonitoringOptions.DatabaseStatisticsPeriodDays = settings.DatabaseStatisticsPeriodDays;

                    config.ResaveSettings();
                }
            }

            return PartialView("_SelfMonitoring", settings);
        }

        [HttpPost]
        public async Task<IActionResult> SaveTelegramSettings(TelegramSettingsViewModel settings)
        {
            if (ModelState.IsValid)
            {
                var changes = await TelegramSettingsChanges.Save(config, settings, GetUserName(), _journal, _telegramBot.StopBotAsync);

                if (changes.Count == 0)
                    _logger.Warn("SaveTelegramSettings: no changes detected");
                else
                    _logger.Info($"SaveTelegramSettings: {TelegramSettingsChanges.Describe(changes, GetUserName())}");

                // The page is drawn again from this answer: it shows the settings as they were
                // saved, not as they were typed. A field is drawn from what the post put into
                // the model state first, so the typed values are taken out of it.
                var saved = TelegramBotSettings.Of(settings);
                settings.BotName = saved.BotName;
                settings.BotToken = saved.BotToken;
                ModelState.Remove(nameof(TelegramSettingsViewModel.BotName));
                ModelState.Remove(nameof(TelegramSettingsViewModel.BotToken));
            }

            return PartialView("_Telegram", settings);
        }

        [HttpGet]
        public Task<string> RestartTelegramBot() => _telegramBot.StartBotAsync();

        [HttpGet]
        public Task<string> CreateBackup() => backupService.CreateBackupAsync();

        // -------- Restore wizard endpoints (Alert Templates only in v1) --------
        // All admin-only via the class-level [AuthorizeIsAdmin]. The 3-step wizard in
        // _RestoreWizard.cshtml drives these: ListBackups -> OpenBackup -> ListAlertTemplates
        // -> RestoreTemplates -> CloseSession.

        [HttpGet]
        public IActionResult ListBackups()
        {
            try { return Json(_restoreService.ListBackups()); }
            catch (Exception ex) { _logger.Error(ex, "ListBackups failed"); return BadRequest(ex.Message); }
        }

        [HttpPost]
        public IActionResult OpenBackup([FromQuery] string fileName)
        {
            try
            {
                var sessionId = _restoreService.OpenBackup(fileName);
                return Json(new { sessionId });
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"OpenBackup failed for '{fileName}'");
                return BadRequest(ex.Message);
            }
        }

        [HttpGet]
        public IActionResult ListAlertTemplates(Guid session)
        {
            try { return Json(_restoreService.ListAlertTemplates(session)); }
            catch (Exception ex)
            {
                _logger.Error(ex, $"ListAlertTemplates failed for session {session}");
                return BadRequest(ex.Message);
            }
        }

        public sealed class RestoreRequest
        {
            public Guid Session { get; set; }
            public List<RestoreRequestItem> Items { get; set; } = [];
        }

        [HttpPost]
        public async Task<IActionResult> RestoreAlertTemplates([FromBody] RestoreRequest request, CancellationToken cancellationToken)
        {
            if (request?.Items == null || request.Items.Count == 0)
                return BadRequest("No templates selected.");

            try
            {
                var result = await _restoreService.RestoreTemplatesAsync(request.Session, request.Items, GetUserName(), cancellationToken);
                return Json(result);
            }
            catch (OperationCanceledException)
            {
                _logger.Info($"RestoreAlertTemplates cancelled for session {request.Session}");
                return BadRequest("Restore cancelled.");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"RestoreAlertTemplates failed for session {request.Session}");
                return BadRequest(ex.Message);
            }
        }

        [HttpPost]
        public IActionResult CloseRestoreSession(Guid session)
        {
            _restoreService.CloseSession(session);
            return Ok();
        }

        [HttpPost]
        public Task<string> CheckSftpConnection(BackupSettingsViewModel settings)
        {
            if (ModelState.IsValid)
            {
                var connection = new SftpConnectionConfig()
                {
                    Address    = settings.Address,
                    Port       = settings.Port,
                    Username   = settings.Username,
                    Password   = settings.Password,
                    RootPath   = settings.RootPath
                };

                if (settings.PrivateKey != null)
                {
                    using (var stream = new StreamReader(settings.PrivateKey.OpenReadStream()))
                    {
                        connection.PrivateKey = stream.ReadToEnd();
                    }
                }

                return backupService.CheckSftpWritePermisionAsync(connection);
            }

            return Task.FromResult("ViewModel is invalid!");
        }

        // A server setting is no tree node: the address journals under its own fixed id, as the bot settings do.
        internal static readonly Guid LogsUiJournalEntityId = new("6B0E2C1A-7D4F-4C83-9E52-1F3A8B6D0C27");

        private static string BuildServerChangesText(IServerConfig config, ServerSettingsViewModel settings, string userName)
        {
            StringBuilder sb = new StringBuilder();

            if ((config.LogsUi.Address ?? string.Empty) != settings.LogsAddress)
                sb.AppendLine($"LogsUi.Address: {config.LogsUi.Address} -> {settings.LogsAddress}");

            if (config.Kestrel.Port != settings.Port)
                sb.AppendLine($"Port: {config.Kestrel.Port} -> {settings.Port}");

            if (config.ServerCertificate.Name != settings.CertificateName)
                sb.AppendLine($"ServerCertificate.Name: {config.ServerCertificate.Name} -> {settings.CertificateName}");

            if (config.ServerCertificate.Key != settings.CertificateKey)
                sb.AppendLine($"ServerCertificate.Key: {config.ServerCertificate.Key} -> {settings.CertificateKey}");

            string changes = sb.ToString();

            if (string.IsNullOrEmpty(changes))
                return null;

            return $"{userName} is changing server config:{Environment.NewLine}{sb.ToString()}";
        }

        private static string BuildBackupChangesText(BackupDatabaseConfig backupConfig, BackupSettingsViewModel backupSettings, string userName)
        {
            StringBuilder sb = new StringBuilder();

            if (backupConfig.IsEnabled != backupSettings.IsEnabled)
                sb.AppendLine($"IsEnabled: {backupConfig.IsEnabled} -> {backupSettings.IsEnabled}");

            if (backupConfig.PeriodHours != backupSettings.BackupPeriodHours)
                sb.AppendLine($"PeriodHours: {backupConfig.PeriodHours} -> {backupSettings.BackupPeriodHours}");

            if (backupConfig.StoragePeriodDays != backupSettings.BackupStoragePeriodDays)
                sb.AppendLine($"StoragePeriodDays: {backupConfig.StoragePeriodDays} -> {backupSettings.BackupStoragePeriodDays}");


            if (backupConfig.SftpConnectionConfig.IsEnabled != backupSettings.IsSftpEnabled)
                sb.AppendLine($"SftpConnectionConfig.IsEnabled: {backupConfig.SftpConnectionConfig.IsEnabled} -> {backupSettings.IsSftpEnabled}");

            if (backupConfig.SftpConnectionConfig.Address != backupSettings.Address)
                sb.AppendLine($"SftpConnectionConfig.Address: {backupConfig.SftpConnectionConfig.Address} -> {backupSettings.Address}");

            if (backupConfig.SftpConnectionConfig.Port != backupSettings.Port)
                sb.AppendLine($"SftpConnectionConfig.Port: {backupConfig.SftpConnectionConfig.Port} -> {backupSettings.Port}");

            if (backupConfig.SftpConnectionConfig.Username != backupSettings.Username)
                sb.AppendLine($"SftpConnectionConfig.Username: {backupConfig.SftpConnectionConfig.Username} -> {backupSettings.Username}");

            if (backupConfig.SftpConnectionConfig.Password != backupSettings.Password)
                sb.AppendLine($"SftpConnectionConfig.Password: {backupConfig.SftpConnectionConfig.Password} -> {backupSettings.Password}");

            if (backupConfig.SftpConnectionConfig.RootPath != backupSettings.RootPath)
                sb.AppendLine($"SftpConnectionConfig.RootPath: {backupConfig.SftpConnectionConfig.RootPath} -> {backupSettings.RootPath}");



            string changes = sb.ToString();

            if (string.IsNullOrEmpty(changes))
                return null;

            return $"{userName} is changing Backup config:{Environment.NewLine}{sb.ToString()}";
        }

        private static string BuildMonitoringChangesText(MonitoringOptions options, MonitoringSettingsViewModel monitoringModel, string userName)
        {
            StringBuilder sb = new StringBuilder();

            if (options.IsMonitoringEnabled != monitoringModel.IsMonitoringEnabled)
                sb.AppendLine($"IsMonitoringEnabled: {options.IsMonitoringEnabled} -> {monitoringModel.IsMonitoringEnabled}");

            if (options.TopHeaviestSensorsCount != monitoringModel.TopHeaviestSensorsCount)
                sb.AppendLine($"TopHeaviestSensorsCount: {options.TopHeaviestSensorsCount} -> {monitoringModel.TopHeaviestSensorsCount}");

            if (options.DatabaseStatisticsPeriodDays != monitoringModel.DatabaseStatisticsPeriodDays)
                sb.AppendLine($"DatabaseStatisticsPeriodDays: {options.DatabaseStatisticsPeriodDays} -> {monitoringModel.DatabaseStatisticsPeriodDays}");

            string changes = sb.ToString();

            if (string.IsNullOrEmpty(changes))
                return null;

            return $"{userName} is changing Monitoring config:{Environment.NewLine}{sb.ToString()}";
        }

        private string GetUserName()
        {
            return (HttpContext.User as HSMServer.Model.Authentication.User)?.Name ?? string.Empty;
        }
    }
}