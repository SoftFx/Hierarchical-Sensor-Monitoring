using HSMServer.Core.Journal;
using HSMServer.Core.TableOfChanges;
using HSMServer.ServerConfiguration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace HSMServer.Model.Configuration
{
    /// <summary>
    /// The three bot settings as one value (#1830): what a save compares, applies and
    /// journals. The web form posts all three; the management surface fills the omitted
    /// ones from the stored settings.
    /// </summary>
    internal readonly record struct TelegramBotSettings(string BotName, string BotToken, bool IsEnabled)
    {
        internal static TelegramBotSettings Of(TelegramConfig config) => new(config.BotName, config.BotToken, config.IsRunning);

        // The form's values as the management surface takes them (#2164): a name and a token
        // pasted with spaces around them are stored without the padding. Saved as typed, a
        // padded token replaced the working one, and the page's Restart ran on it.
        internal static TelegramBotSettings Of(TelegramSettingsViewModel posted) =>
            new(posted.BotName?.Trim(), posted.BotToken?.Trim(), posted.IsEnabled);
    }


    /// <summary>
    /// Which of the three bot settings a save changes — the one definition of it, so what is
    /// journaled and what is applied cannot drift apart. An absent and an empty token or name
    /// are the same value: a server that was never configured holds nulls, and the web form
    /// posts an empty field as an empty string.
    /// </summary>
    internal readonly record struct TelegramBotSettingsDiff(bool EnabledChanged, bool TokenChanged, bool NameChanged)
    {
        internal bool Any => EnabledChanged || TokenChanged || NameChanged;

        internal static TelegramBotSettingsDiff Between(TelegramBotSettings current, TelegramBotSettings posted) => new(
            EnabledChanged: current.IsEnabled != posted.IsEnabled,
            TokenChanged: JournalAppender.Change.SecretChanged(current.BotToken ?? string.Empty, posted.BotToken ?? string.Empty),
            NameChanged: (current.BotName ?? string.Empty) != (posted.BotName ?? string.Empty));
    }


    /// <summary>
    /// One save of the Telegram bot settings (#1824, #1828): what it changes, the log line
    /// of the save and its journal records. The bot token is a secret: the log and the
    /// journal say THAT it changed, never the old or the new value. Shared by the settings
    /// page and the management surface (#1830).
    /// </summary>
    internal static class TelegramSettingsChanges
    {
        /// <summary>
        /// One changed setting: the journal record of the change and the save's log line
        /// for it.
        /// </summary>
        internal sealed record Change(JournalAppender.Change Record, string LogLine);


        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(nameof(TelegramSettingsChanges));

        // A server setting is no tree node: the bot settings journal under their own fixed
        // id, so the journal's entity filter can address them.
        internal static readonly Guid JournalEntityId = new("D1D5B7C3-6E2A-4B9F-9A71-3C8E2F6A4D15");

        internal const string JournalEnviroment = "Telegram bot settings update";


        /// <summary>
        /// The save of the settings page: the changes of the posted form, applied to the
        /// configuration and persisted, then journaled — the journal never precedes the
        /// write it records. Nothing is applied and nothing is journaled when nothing
        /// changed. A save that clears the bot token stops the bot once both have landed
        /// (#2100): with no token stored there is nothing for it to run on.
        /// <paramref name="stopTheBot"/> is the bot's own stop; what it answers or throws is
        /// logged and never fails the save, which has landed by then.
        /// </summary>
        internal static async Task<IReadOnlyList<Change>> Save(IServerConfig config, TelegramSettingsViewModel posted, string userName,
            JournalAppender journal, Func<Task<string>> stopTheBot)
        {
            var current = TelegramBotSettings.Of(config.Telegram);
            var target = TelegramBotSettings.Of(posted);
            var diff = TelegramBotSettingsDiff.Between(current, target);

            if (!diff.Any)
                return [];

            var changes = Between(diff, current, target);

            Apply(config, diff, target);

            Write(changes, journal, InitiatorInfo.AsUser(userName));

            // An absent and an empty token are the same value, and neither is one to run on.
            if (diff.TokenChanged && string.IsNullOrEmpty(target.BotToken))
                await StopTheBotAndLogAsync(stopTheBot);

            return changes;
        }

        // The stop of a save that cleared the token, and what it came to. The save has landed
        // by now, so what the stop answers or throws goes to the log and nowhere else: a
        // failure answered to the page would read as "not saved", and the same save again
        // would change nothing and stop nothing.
        private static async Task StopTheBotAndLogAsync(Func<Task<string>> stopTheBot)
        {
            try
            {
                if (await stopTheBot() is { Length: > 0 } error)
                    _logger.Warn($"The Telegram bot token was cleared, but the bot did not stop cleanly: {error}");
                else
                    _logger.Info("The Telegram bot token was cleared: the bot is stopped.");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "The Telegram bot token was cleared, but stopping the bot threw.");
            }
        }

        /// <summary>
        /// The changed settings of the save, in the order the log always listed them. An
        /// absent and an empty value are the same setting: a server that was never
        /// configured holds nulls, and the form posts an empty field as an empty string.
        /// </summary>
        internal static List<Change> Between(TelegramConfig current, TelegramSettingsViewModel posted)
        {
            var currentSettings = TelegramBotSettings.Of(current);
            var postedSettings = TelegramBotSettings.Of(posted);

            return Between(TelegramBotSettingsDiff.Between(currentSettings, postedSettings), currentSettings, postedSettings);
        }

        /// <inheritdoc cref="Between(TelegramConfig, TelegramSettingsViewModel)"/>
        internal static List<Change> Between(TelegramBotSettingsDiff diff, TelegramBotSettings current, TelegramBotSettings posted)
        {
            var changes = new List<Change>();

            if (diff.EnabledChanged)
                changes.Add(new(new("Enable messages", $"{current.IsEnabled}", $"{posted.IsEnabled}"),
                    $"IsRunning: {current.IsEnabled} -> {posted.IsEnabled}"));

            if (diff.TokenChanged)
                changes.Add(new(JournalAppender.Change.OfSecret("Bot token", current.BotToken, posted.BotToken),
                    "BotToken: changed"));

            if (diff.NameChanged)
            {
                var currentName = current.BotName ?? string.Empty;
                var postedName = posted.BotName ?? string.Empty;

                changes.Add(new(new("Bot name", currentName, postedName), $"BotName: {currentName} -> {postedName}"));
            }

            return changes;
        }

        /// <summary>
        /// Applies a save to the configuration and persists it. Only a setting that changes
        /// is written: one that keeps its value is not saved over, so a writer of another
        /// setting racing this one is not overwritten.
        /// </summary>
        internal static void Apply(IServerConfig config, TelegramBotSettingsDiff diff, TelegramBotSettings target)
        {
            if (diff.EnabledChanged)
                config.Telegram.IsRunning = target.IsEnabled;

            if (diff.TokenChanged)
                config.Telegram.BotToken = target.BotToken;

            if (diff.NameChanged)
                config.Telegram.BotName = target.BotName;

            config.ResaveSettings();
        }

        // The log line of the save; null when nothing changed.
        internal static string Describe(IReadOnlyList<Change> changes, string userName)
        {
            if (changes.Count == 0)
                return null;

            var sb = new StringBuilder($"{userName} is changing Telegram config:{Environment.NewLine}");

            foreach (var change in changes)
                sb.AppendLine(change.LogLine);

            return sb.ToString();
        }

        /// <summary>Leaves one serverSettings record per change; no changes, no record.</summary>
        internal static void Write(IReadOnlyList<Change> changes, JournalAppender journal, InitiatorInfo initiator) =>
            journal.Write(JournalEntityId, JournalKinds.ServerSettings, JournalEnviroment, "Telegram bot", initiator,
                changes.Select(c => c.Record).ToList());
    }
}
