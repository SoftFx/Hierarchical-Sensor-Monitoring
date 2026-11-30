using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NLog.Config;
using NLog.Targets;

namespace HSMServer.Core.Tests.Infrastructure
{
    // A Warn+ rule for the TreeValuesCache logger beside whatever is configured; keeps the lines about the one
    // sensor a test names. The rule goes into the process-wide NLog configuration, which the test classes that run
    // in parallel change through this class only, under one lock.
    internal sealed class WarnCapture : IDisposable
    {
        private const string LoggerName = "TreeValuesCache";

        private static readonly object ConfigurationGate = new();

        private readonly string _path;
        private readonly MemoryTarget _memory = new() { Layout = "${message}" };
        private readonly LoggingRule _rule;
        private readonly LoggingConfiguration _config;


        public WarnCapture(string path)
        {
            _path = path;

            lock (ConfigurationGate)
            {
                _config = LogManager.Configuration ?? new LoggingConfiguration();
                _rule = new LoggingRule(LoggerName, LogLevel.Warn, _memory);
                _config.LoggingRules.Add(_rule);

                if (LogManager.Configuration is null)
                    LogManager.Configuration = _config;
                else
                    LogManager.ReconfigExistingLoggers();
            }
        }

        public List<string> Lines => _memory.Logs.Where(l => l.Contains($"'{_path}'")).ToList();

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
