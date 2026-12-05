using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NLog.Config;
using NLog.Targets;

namespace HSMServer.Core.Tests.Infrastructure
{
    // A rule for one logger (TreeValuesCache by default) beside whatever is configured, from a level up (Warn by
    // default, so Error lines are kept too); keeps the lines a test names. The rule goes into the process-wide NLog
    // configuration, which the test classes that run in parallel change through this class only, under one lock.
    internal sealed class WarnCapture : IDisposable
    {
        private const string LoggerName = "TreeValuesCache";

        private static readonly object ConfigurationGate = new();

        private readonly Func<string, bool> _keep;
        private readonly MemoryTarget _memory;
        private readonly LoggingRule _rule;
        private readonly LoggingConfiguration _config;


        // The lines that name the sensor's path in quotes.
        public WarnCapture(string path, LogLevel minLevel = null) : this(line => line.Contains($"'{path}'"), minLevel) { }


        // The lines `keep` accepts, from `minLevel` up, of the logger `loggerName` (TreeValuesCache by default; "*" for all),
        // written with `layout` ("${message}" by default).
        public WarnCapture(Func<string, bool> keep, LogLevel minLevel, string loggerName = null, string layout = null)
        {
            _keep = keep;
            _memory = new MemoryTarget { Layout = layout ?? "${message}" };

            lock (ConfigurationGate)
            {
                _config = LogManager.Configuration ?? new LoggingConfiguration();
                _rule = new LoggingRule(loggerName ?? LoggerName, minLevel ?? LogLevel.Warn, _memory);
                _config.LoggingRules.Add(_rule);

                if (LogManager.Configuration is null)
                    LogManager.Configuration = _config;
                else
                    LogManager.ReconfigExistingLoggers();
            }
        }

        public List<string> Lines => _memory.Logs.Where(line => _keep(line)).ToList();

        public void Dispose()
        {
            lock (ConfigurationGate)
            {
                _config.LoggingRules.Remove(_rule);
                LogManager.ReconfigExistingLoggers();
            }
        }
    }
}
