using NLog;
using NLog.Config;
using NLog.Targets;
using NLog.Targets.Wrappers;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Logging
{
    // The age limit of HSM's own log archives (Logs.RetentionDays). nlog.config keeps the file names, the daily and
    // 100 MB rotation and the cap of 60 archives per target; this adds NLog's MaxArchiveDays to every file target.
    // NLog applies both limits itself whenever it opens a target's file: on the first write after a start and on
    // every rotation. It decides an archive's age by the file's creation time (on Linux, without a birth time, the
    // older of its change and modification times) and removes only the archives of that target.
    public static class LogArchiveRetention
    {
        // Sets the age limit on every file target of the configuration and returns their names. 0 means no limit.
        public static IReadOnlyList<string> Apply(LoggingConfiguration configuration, int retentionDays)
        {
            var names = new List<string>();

            if (configuration is null)
                return names;

            // AllTargets lists a wrapped target beside its wrapper; each file target is counted once, by the name
            // nlog.config gives it (the wrapper's, so the named targets go first).
            var files = new HashSet<FileTarget>();

            foreach (var target in configuration.ConfiguredNamedTargets.Concat(configuration.AllTargets))
                if (Unwrap(target) is FileTarget file && files.Add(file))
                {
                    file.MaxArchiveDays = retentionDays;
                    names.Add(target.Name);
                }

            return names;
        }

        // Applies the limit now and to every configuration NLog activates later: nlog.config has autoReload, and a
        // reloaded configuration comes from the file, without the limit.
        public static IReadOnlyList<string> Install(LogFactory factory, int retentionDays)
        {
            factory.ConfigurationChanged += (_, args) => Apply(args.ActivatedConfiguration, retentionDays);

            return Apply(factory.Configuration, retentionDays);
        }


        private static Target Unwrap(Target target)
        {
            for (var depth = 0; target is WrapperTargetBase wrapper && depth < 4; depth++)
                target = wrapper.WrappedTarget;

            return target;
        }
    }
}
