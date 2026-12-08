using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HSMServer.ServerConfiguration
{
    // Where product logs are stored (ADR-0026, #2036). Off by default: a server without the section, or with Mode Off,
    // has every log feature off. A section with errors also switches logs off, with one Error line at startup; it never
    // stops the server. Passwords are never here: a login names a file in Config/LogStoreSecrets.
    public sealed partial class LogStoreConfig
    {
        public const string SectionName = "LogStore";

        public const string SecretsFolderName = "LogStoreSecrets";

        // The environment variable compose passes to the app: the address hosts reach HSM's Caddy at.
        public const string DomainVariable = "HSM_DOMAIN";


        [JsonConverter(typeof(JsonStringEnumConverter))]
        public LogStoreMode Mode { get; set; } = LogStoreMode.Off;

        public ExistingLogStoreConfig Existing { get; set; } = new();

        public BundledLogStoreConfig Bundled { get; set; } = new();

        // The schedule and limits of the sensors from logs (#2041); every key is optional.
        public LogSensorsConfig Sensors { get; set; } = new();


        // The result of Resolve: the options the server uses (Off when there are errors).
        [JsonIgnore]
        public LogStoreOptions Options { get; private set; } = LogStoreOptions.Off;

        // The result of Resolve for the sensors from logs: the defaults when the Sensors section has problems (warned).
        [JsonIgnore]
        public LogSensorOptions SensorOptions { get; private set; } = LogSensorOptions.Default;

        // The section as the file held it when it could not be bound (a value of the wrong type): written back as it
        // was, so the resave does not replace the operator's section with the defaults.
        [JsonIgnore]
        public JsonNode UnboundSection { get; private set; }

        // The problems Resolve found; empty when the section is off and well-formed, or complete.
        [JsonIgnore]
        public IReadOnlyList<string> Errors { get; private set; } = [];

        // What Resolve could not use but does not switch logs off for (a retention it cannot read is unknown).
        [JsonIgnore]
        public IReadOnlyList<string> Warnings { get; private set; } = [];

        private string _bindError;


        [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
        internal static partial Regex ClassNameRegex();

        // A field name the store accepts in _stream_fields and LogsQL takes unquoted: no '=', '}' or ',' (ADR-0026,
        // point 5).
        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_.-]{0,127}$")]
        internal static partial Regex FieldNameRegex();

        // A size as the store's -retention.maxDiskSpaceUsageBytes takes it: bytes, or a number with a decimal or binary unit.
        [GeneratedRegex("^[0-9]{1,15}(\\.[0-9]{1,6})?(KB|MB|GB|TB|PB|KiB|MiB|GiB|TiB|PiB)?$")]
        private static partial Regex SizeRegex();


        // The bundled store's write login of a class and tenant (ADR-0026, point 24): HSM's Caddy forces the tenant
        // encoded here, so a host given this login writes into this tenant only.
        public static LogStoreLogin BundledWriteLogin(string className, uint accountId, uint projectId) =>
            new($"tenant-{accountId}-{projectId}", $"logs-{className}-{accountId}-{projectId}");


        // Binds the section without ever throwing: a value of the wrong type ("Mode": "bundeld", "AccountId": "x")
        // switches logs off, is reported by Resolve and keeps the section as written.
        public static LogStoreConfig Bind(IConfigurationSection section)
        {
            string error;

            try
            {
                var config = section.Get<LogStoreConfig>() ?? new LogStoreConfig();

                // The binder skips a list entry it cannot convert without a word; the resave would then drop it.
                error = FindDroppedEntry(section, config);

                if (error is null)
                    return config;
            }
            catch (InvalidOperationException ex)
            {
                error = ex.GetBaseException().Message;
            }

            return new LogStoreConfig
            {
                UnboundSection = ToJson(section),
                _bindError = $"{SectionName} could not be read ({error}); the section is kept as written.",
            };
        }

        private static string FindDroppedEntry(IConfigurationSection section, LogStoreConfig config)
        {
            const string classesKey = $"{nameof(Existing)}:{nameof(ExistingLogStoreConfig.Classes)}";

            var classes = section.GetSection(classesKey).GetChildren().ToList();
            var bound = config.Existing?.Classes ?? [];

            if (classes.Count != bound.Count)
                return $"an entry of {SectionName}:{classesKey} has a value of the wrong type";

            for (var i = 0; i < classes.Count; i++)
            {
                var tenants = classes[i].GetSection(nameof(ExistingLogStoreClassConfig.Tenants)).GetChildren().Count();

                if (tenants != (bound[i]?.Tenants?.Count ?? 0))
                    return $"an entry of {SectionName}:{classesKey}:{i}:{nameof(ExistingLogStoreClassConfig.Tenants)} has a value of the wrong type";
            }

            return null;
        }

        // The switch of the bundled store in .env, which compose passes to the app and to Caddy: Caddy opens the write
        // routes only with this value, and the app uses the Bundled section only with it, so the two never disagree.
        public const string ModeVariable = "HSM_LOGS_MODE";

        public const string BundledModeValue = "bundled";

        // The environment variable compose passes with the retention of a bundled class (the store's -retentionPeriod).
        public static string RetentionVariable(string className) =>
            $"HSM_LOGS_{className.ToUpperInvariant().Replace('-', '_')}_RETENTION";

        // The environment variable compose passes with the disk cap of a bundled class (the store's
        // -retention.maxDiskSpaceUsageBytes): read for display only (#2043).
        public static string MaxDiskVariable(string className) =>
            $"HSM_LOGS_{className.ToUpperInvariant().Replace('-', '_')}_MAX_DISK";

        // The disk cap docker-compose.yml gives a bundled class whose variable is not set (both classes alike).
        private const string BundledDefaultMaxDisk = "50GiB";

        // The bundled classes, with the retention docker-compose.yml gives one whose variable is not set. Only these
        // have a store (logs-<class>), a write route in Caddy's entrypoint and a retention variable.
        private static readonly Dictionary<string, string> _bundledDefaultRetention = new(StringComparer.Ordinal)
        {
            ["short"] = "60d",
            ["long"] = "365d",
        };


        // Validates the section and builds Options. Returns the problems (empty when off and well-formed, or complete).
        // hsmDomain: the HSM_DOMAIN of the deployment, the default public address of the bundled store.
        // environment: reads an environment variable (the bundled classes' retention); null: none is set.
        public List<string> Resolve(string hsmDomain, Func<string, string> environment = null)
        {
            var errors = new List<string>();
            var warnings = new List<string>();

            environment ??= _ => null;
            var composeBundled = environment(ModeVariable) == BundledModeValue;

            Options = LogStoreOptions.Off;

            if (_bindError is not null)
                errors.Add(_bindError);
            else if (Mode == LogStoreMode.Existing)
                ResolveExisting(errors, warnings);
            else if (Mode == LogStoreMode.Bundled && !composeBundled)
                errors.Add($"{SectionName}.{nameof(Mode)} is Bundled, but .env does not say {ModeVariable}={BundledModeValue} " +
                           $"(it switches the bundled store on in HSM's Caddy too; was '{environment(ModeVariable)}').");
            else if (Mode == LogStoreMode.Bundled)
                ResolveBundled(hsmDomain, environment, errors, warnings);
            else if (Mode != LogStoreMode.Off)
                errors.Add($"{SectionName}.{nameof(Mode)} = {(int)Mode} is not one of Off, Existing, Bundled.");

            if (errors.Count > 0)
                Options = LogStoreOptions.Off;

            SensorOptions = ResolveSensors(warnings);

            if (composeBundled && Mode != LogStoreMode.Bundled && _bindError is null)
                warnings.Add($".env says {ModeVariable}={BundledModeValue}, but {SectionName}.{nameof(Mode)} is {Mode}: HSM does not use the " +
                             "bundled store, while HSM's Caddy keeps the write routes of any logins left in Config/LogStoreSecrets open.");

            Errors = errors;
            Warnings = errors.Count > 0 ? [] : warnings;

            return errors;
        }


        // A mistake in the tuning of the sensors from logs does not switch logs off: the sensors run with the defaults.
        private LogSensorOptions ResolveSensors(List<string> warnings)
        {
            if (_bindError is not null || Sensors is null)
                return LogSensorOptions.Default;

            var options = Sensors.ToOptions();
            var problems = options.Problems();

            if (problems.Length == 0)
                return options;

            warnings.Add($"{SectionName}.{nameof(Sensors)} has problems, the sensors from logs run with the defaults: " +
                         string.Join(" ", problems.Select(p => $"{nameof(Sensors)}.{p}")));

            return LogSensorOptions.Default;
        }

        private static TimeSpan? ToRetention(string text, string key, List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            if (LogStoreRetention.TryParse(text, out var retention))
                return retention;

            warnings.Add($"{key} = '{text}' is not a retention (60d, 1y, 4w): unknown, so agents keep their uploaded files.");
            return null;
        }

        // For display only: a value that is not a size is shown as unknown, with a warning; logs stay on.
        private static string ToMaxDisk(string text, string key, List<string> warnings)
        {
            text = text?.Trim();

            if (string.IsNullOrEmpty(text))
                return null;

            if (SizeRegex().IsMatch(text))
                return text;

            warnings.Add($"{key} is not a size (50GiB, 500MB, a number of bytes): the disk cap of the class is shown as unknown.");
            return null;
        }

        private void ResolveExisting(List<string> errors, List<string> warnings)
        {
            var existing = Existing ?? new ExistingLogStoreConfig();
            var prefix = $"{SectionName}.{nameof(Existing)}";
            var classes = existing.Classes ?? [];
            var targets = new List<LogStoreTarget>();

            if (classes.Count == 0)
                errors.Add($"{prefix}.{nameof(ExistingLogStoreConfig.Classes)} is empty: list the storage classes, each with its address, logins and tenants.");

            for (var c = 0; c < classes.Count; c++)
            {
                var storageClass = classes[c] ?? new ExistingLogStoreClassConfig();
                var at = $"{prefix}.{nameof(ExistingLogStoreConfig.Classes)}[{c}]";

                CheckClassName(storageClass.Name, $"{at}.{nameof(ExistingLogStoreClassConfig.Name)}", errors);

                if (classes.Take(c).Any(other => other?.Name == storageClass.Name))
                    errors.Add($"{at}: the class '{storageClass.Name}' is listed twice.");

                var writeUri = ToUri(storageClass.WriteUrl, $"{at}.{nameof(ExistingLogStoreClassConfig.WriteUrl)}", errors);
                var readUri = string.IsNullOrWhiteSpace(storageClass.ReadUrl)
                    ? writeUri
                    : ToUri(storageClass.ReadUrl, $"{at}.{nameof(ExistingLogStoreClassConfig.ReadUrl)}", errors);
                // Published to every viewer of a product (the log catalog): only an address set to be read at, never
                // the write address HSM's own reads fall back to.
                var queryUri = string.IsNullOrWhiteSpace(storageClass.QueryUrl)
                    ? string.IsNullOrWhiteSpace(storageClass.ReadUrl) ? null : readUri
                    : ToUri(storageClass.QueryUrl, $"{at}.{nameof(ExistingLogStoreClassConfig.QueryUrl)}", errors);
                var uiUri = string.IsNullOrWhiteSpace(storageClass.UiUrl)
                    ? null
                    : ToUri(storageClass.UiUrl, $"{at}.{nameof(ExistingLogStoreClassConfig.UiUrl)}", errors);

                CheckField(storageClass.NameField, $"{at}.{nameof(ExistingLogStoreClassConfig.NameField)}", errors);

                var retention = ToRetention(storageClass.Retention, $"{at}.{nameof(ExistingLogStoreClassConfig.Retention)}", warnings);

                var write = ToLogin(storageClass.Write, $"{at}.{nameof(ExistingLogStoreClassConfig.Write)}", errors);
                var read = ToLogin(storageClass.Read, $"{at}.{nameof(ExistingLogStoreClassConfig.Read)}", errors);
                var delete = ToLogin(storageClass.Delete, $"{at}.{nameof(ExistingLogStoreClassConfig.Delete)}", errors);

                var tenants = storageClass.Tenants ?? [];

                if (tenants.Count == 0)
                    errors.Add($"{at}.{nameof(ExistingLogStoreClassConfig.Tenants)} is empty: list the tenants hosts write to, each with its stream fields.");

                for (var t = 0; t < tenants.Count; t++)
                {
                    var tenant = tenants[t] ?? new LogStoreTenantConfig();
                    var tenantAt = $"{at}.{nameof(ExistingLogStoreClassConfig.Tenants)}[{t}]";

                    if (tenants.Take(t).Any(other => other?.AccountId == tenant.AccountId && other?.ProjectId == tenant.ProjectId))
                        errors.Add($"{tenantAt}: the tenant {tenant.AccountId}:{tenant.ProjectId} is listed twice.");

                    if (RenamedStampedFields(tenant.StreamFields) is { } renamed)
                    {
                        warnings.Add($"{tenantAt}.{nameof(LogStoreTenantConfig.StreamFields)} named application and log, the fields HSM's hosts " +
                                     $"stamped before #2118: now '{renamed}' (was '{tenant.StreamFields}'), written back to the settings.");
                        // The resave after Resolve keeps the new list.
                        tenant.StreamFields = renamed;
                    }

                    var streamFields = SplitFields(tenant.StreamFields, $"{tenantAt}.{nameof(LogStoreTenantConfig.StreamFields)}", errors);
                    var tenantWrite = tenant.Write is null ? write : ToLogin(tenant.Write, $"{tenantAt}.{nameof(LogStoreTenantConfig.Write)}", errors);
                    var tenantRead = tenant.Read is null ? read : ToLogin(tenant.Read, $"{tenantAt}.{nameof(LogStoreTenantConfig.Read)}", errors);
                    var tenantDelete = tenant.Delete is null ? delete : ToLogin(tenant.Delete, $"{tenantAt}.{nameof(LogStoreTenantConfig.Delete)}", errors);

                    if (writeUri is null || readUri is null)
                        continue;

                    targets.Add(new LogStoreTarget
                    {
                        ClassName = storageClass.Name,
                        WriteUri = writeUri,
                        Write = tenantWrite,
                        AccountId = tenant.AccountId,
                        ProjectId = tenant.ProjectId,
                        StreamFields = streamFields,
                        NameField = storageClass.NameField,
                        ReadUri = readUri,
                        Read = tenantRead,
                        Delete = tenantDelete,
                        QueryUri = queryUri,
                        UiUri = uiUri,
                        IsBundled = false,
                        Retention = retention,
                    });
                }
            }

            if (errors.Count == 0)
                Options = new LogStoreOptions
                {
                    Mode = LogStoreMode.Existing,
                    Targets = targets,
                    AllowUntrustedCertificate = existing.AllowUntrustedCertificate,
                };
        }

        private void ResolveBundled(string hsmDomain, Func<string, string> environment, List<string> errors, List<string> warnings)
        {
            var bundled = Bundled ?? new BundledLogStoreConfig();
            var prefix = $"{SectionName}.{nameof(Bundled)}";

            var classes = (bundled.Classes ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (classes.Length == 0)
                errors.Add($"{prefix}.{nameof(BundledLogStoreConfig.Classes)} is empty: name the storage classes of docker-compose.yml (short,long).");

            foreach (var name in classes)
                if (!_bundledDefaultRetention.ContainsKey(name))
                    errors.Add($"{prefix}.{nameof(BundledLogStoreConfig.Classes)}: '{name}' is not a class of docker-compose.yml " +
                               $"({string.Join(", ", _bundledDefaultRetention.Keys)}): it has no store and no write route.");

            if (classes.Distinct(StringComparer.Ordinal).Count() != classes.Length)
                errors.Add($"{prefix}.{nameof(BundledLogStoreConfig.Classes)} names a class twice (was '{bundled.Classes}').");

            var tenants = new List<(uint Account, uint Project)>();

            foreach (var text in (bundled.Tenants ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = text.Split(':');

                if (parts.Length != 2 || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var account)
                    || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var project))
                    errors.Add($"{prefix}.{nameof(BundledLogStoreConfig.Tenants)}: '{text}' is not a tenant (AccountID:ProjectID, e.g. 0:0).");
                else if (tenants.Contains((account, project)))
                    errors.Add($"{prefix}.{nameof(BundledLogStoreConfig.Tenants)} names the tenant {text} twice.");
                else
                    tenants.Add((account, project));
            }

            if (tenants.Count == 0 && !errors.Any(e => e.Contains(nameof(BundledLogStoreConfig.Tenants))))
                errors.Add($"{prefix}.{nameof(BundledLogStoreConfig.Tenants)} is empty: at least one tenant (0:0).");

            Uri publicUri = null;

            if (!string.IsNullOrWhiteSpace(bundled.PublicUrl))
                publicUri = ToUri(bundled.PublicUrl, $"{prefix}.{nameof(BundledLogStoreConfig.PublicUrl)}", errors);
            else if (string.IsNullOrWhiteSpace(hsmDomain) || !Uri.TryCreate($"https://{hsmDomain.Trim()}", UriKind.Absolute, out publicUri))
                errors.Add($"The bundled store needs the address hosts write to: {DomainVariable} (set by docker-compose.yml from .env) " +
                           $"or {prefix}.{nameof(BundledLogStoreConfig.PublicUrl)}.");

            if (errors.Count > 0)
                return;

            var retentions = classes.ToDictionary(name => name, name =>
            {
                var variable = RetentionVariable(name);
                var text = environment(variable);

                if (string.IsNullOrWhiteSpace(text))
                    text = _bundledDefaultRetention.GetValueOrDefault(name);

                return ToRetention(text, variable, warnings);
            }, StringComparer.Ordinal);

            var maxDisks = classes.ToDictionary(name => name, name =>
            {
                var variable = MaxDiskVariable(name);
                var text = environment(variable);

                return ToMaxDisk(string.IsNullOrWhiteSpace(text) ? BundledDefaultMaxDisk : text, variable, warnings);
            }, StringComparer.Ordinal);

            var targets = (from name in classes
                           from tenant in tenants
                           select new LogStoreTarget
                           {
                               ClassName = name,
                               // HSM's Caddy: the write route of the class, which checks the login and forces its tenant.
                               WriteUri = new Uri($"{publicUri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/logs/{name}"),
                               Write = BundledWriteLogin(name, tenant.Account, tenant.Project),
                               AccountId = tenant.Account,
                               ProjectId = tenant.Project,
                               StreamFields = LogStoreOptions.BundledStreamFields,
                               NameField = LogStoreOptions.BundledNameField,
                               // The compose service logs-<class>, with -http.pathPrefix=/logs/<class> (ADR-0026, point 23),
                               // inside the compose network: no login.
                               ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                               IsBundled = true,
                               Retention = retentions[name],
                               MaxDisk = maxDisks[name],
                           }).ToList();

            Options = new LogStoreOptions
            {
                Mode = LogStoreMode.Bundled,
                Targets = targets,
            };
        }

        private static Uri ToUri(string text, string key, List<string> errors)
        {
            if (Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.UserInfo))
                return uri;

            // An address with a user part is not quoted: it may hold a password.
            var was = text?.Contains('@') == true ? "an address with a user part, not shown" : $"'{text}'";

            errors.Add($"{key} must be an absolute http(s) address with an optional path prefix and no query or login (was {was}).");
            return null;
        }

        private static void CheckClassName(string name, string key, List<string> errors)
        {
            if (name is null || !ClassNameRegex().IsMatch(name))
                errors.Add($"{key}: '{name}' is not a class name (lower-case letters, digits and '-', starting with a letter, at most 32).");
        }

        private static void CheckField(string name, string key, List<string> errors)
        {
            if (name is null || !FieldNameRegex().IsMatch(name))
                errors.Add($"{key}: '{name}' is not a field name (letters, digits, '_', '.', '-', not starting with a digit).");
        }

        // #2118 renamed the fields HSM's hosts stamp on every line from application and log to module and kind. A tenant's
        // stream fields that name both old fields (and neither new one) were set for HSM's lines: the new list, the order
        // kept; null when there is nothing to rename. Any other list is the operator's own and stays as set.
        internal static string RenamedStampedFields(string text)
        {
            var fields = (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (!fields.Contains("application", StringComparer.Ordinal) || !fields.Contains("log", StringComparer.Ordinal) ||
                fields.Contains("module", StringComparer.Ordinal) || fields.Contains("kind", StringComparer.Ordinal))
                return null;

            return string.Join(",", fields.Select(f => f switch { "application" => "module", "log" => "kind", _ => f }));
        }

        private static IReadOnlyList<string> SplitFields(string text, string key, List<string> errors)
        {
            var fields = (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var field in fields)
                CheckField(field, key, errors);

            if (fields.Distinct(StringComparer.Ordinal).Count() != fields.Length)
                errors.Add($"{key} names a field twice (was '{text}').");

            return fields;
        }

        private static LogStoreLogin ToLogin(LogStoreLoginConfig login, string key, List<string> errors)
        {
            if (login is null || string.IsNullOrWhiteSpace(login.User))
                return null;

            if (login.User.Contains(':'))
                errors.Add($"{key}.{nameof(LogStoreLoginConfig.User)} contains ':', which basic auth cannot carry.");

            if (!LogStoreSecretFolder.IsValidName(login.PasswordSecret))
                errors.Add($"{key}.{nameof(LogStoreLoginConfig.PasswordSecret)} = '{login.PasswordSecret}' is not a secret file name " +
                           $"(letters, digits, '_' and '-'; the file lies in Config/{SecretsFolderName}/).");

            return new LogStoreLogin(login.User.Trim(), login.PasswordSecret);
        }

        // The configuration view of a section as JSON: an object, or an array when the keys are 0..n-1; values are the
        // strings the file held (the binder converts them on the next start).
        private static JsonNode ToJson(IConfigurationSection section)
        {
            var children = section.GetChildren().ToList();

            if (children.Count == 0)
                return section.Value is null ? null : JsonValue.Create(section.Value);

            if (children.Select((c, i) => c.Key == i.ToString(CultureInfo.InvariantCulture)).All(x => x))
                return new JsonArray(children.Select(ToJson).ToArray());

            var result = new JsonObject();

            foreach (var child in children)
                result[child.Key] = ToJson(child);

            return result;
        }
    }


    public sealed class ExistingLogStoreConfig
    {
        // An existing store with a certificate the server does not trust (its own CA): HSM's reads skip verification.
        public bool AllowUntrustedCertificate { get; set; }

        public List<ExistingLogStoreClassConfig> Classes { get; set; }
    }


    public sealed class ExistingLogStoreClassConfig
    {
        // The storage class: short, long, or any name the store appears under.
        public string Name { get; set; } = string.Empty;

        // The address hosts post to through the store's proxy, with an optional path prefix:
        // https://logs.example.com or https://proxy.example.com/vl. Its proxy must not limit a body below 1 MB.
        public string WriteUrl { get; set; } = string.Empty;

        // The address HSM reads from; empty: WriteUrl.
        public string ReadUrl { get; set; } = string.Empty;

        // The address people and AI agents query the store at, under its own access (the log catalog shows it to every
        // viewer of a product, #2042); empty: ReadUrl; neither set: none, never WriteUrl (the class cannot be queried
        // from the catalog). Set it when HSM reads through an address others cannot reach.
        public string QueryUrl { get; set; } = string.Empty;

        // The store's web UI (vmui), for links; empty: none.
        public string UiUrl { get; set; } = string.Empty;

        // The field the lines of this store carry the log name in (ADR-0026, point 1).
        public string NameField { get; set; } = LogStoreOptions.BundledNameField;

        // How long the store keeps this class, as its -retentionPeriod (60d, 1y); empty: unknown, and agents then keep
        // the files they uploaded.
        public string Retention { get; set; } = string.Empty;

        // The logins of the class; a tenant's own logins replace them (a proxy that chooses the tenant by login).
        public LogStoreLoginConfig Write { get; set; }

        public LogStoreLoginConfig Read { get; set; }

        // Optional (#2043, step 8.7): the login HSM deletes lines by filter with, through ReadUrl's /delete endpoints (the
        // store needs -delete.enable). None: the class's lines cannot be deleted from HSM (deletionAvailable false).
        public LogStoreLoginConfig Delete { get; set; }

        public List<LogStoreTenantConfig> Tenants { get; set; }
    }


    public sealed class LogStoreTenantConfig
    {
        public uint AccountId { get; set; }

        public uint ProjectId { get; set; }

        // Comma-separated: exactly the stream fields this tenant's lines already use (ADR-0026, point 2). A string, not a
        // list: the binder appends file entries to an initialized list, which would grow on every resave.
        public string StreamFields { get; set; } = string.Empty;

        // The logins of this tenant; null: the class's.
        public LogStoreLoginConfig Write { get; set; }

        public LogStoreLoginConfig Read { get; set; }

        public LogStoreLoginConfig Delete { get; set; }
    }


    public sealed class LogStoreLoginConfig
    {
        public string User { get; set; } = string.Empty;

        // The name of the file in Config/LogStoreSecrets that holds the password.
        public string PasswordSecret { get; set; } = string.Empty;
    }


    // LogStore:Sensors (#2041): the schedule and limits of the sensors from logs, in whole minutes, seconds and hours.
    public sealed class LogSensorsConfig
    {
        public int StreamPeriodMinutes { get; set; } = 5;

        public int CredentialsPeriodMinutes { get; set; } = 15;

        public int CredentialsWindowMinutes { get; set; } = 60;

        public int SettleMinutes { get; set; } = 2;

        public int MaxConcurrentQueries { get; set; } = 2;

        public int MaxConcurrentQueriesPerClass { get; set; } = 1;

        public int QueryTimeoutSeconds { get; set; } = 30;

        public int TickBudgetSeconds { get; set; } = 50;

        public int CatchUpHorizonHours { get; set; } = 24;

        public int MaxWindowsPerJobPerTick { get; set; } = 4;

        public int MaxStreamsPerProduct { get; set; } = 500;


        public LogSensorOptions ToOptions() => LogSensorOptions.Default with
        {
            StreamPeriod = TimeSpan.FromMinutes(StreamPeriodMinutes),
            CredentialsPeriod = TimeSpan.FromMinutes(CredentialsPeriodMinutes),
            CredentialsWindow = TimeSpan.FromMinutes(CredentialsWindowMinutes),
            Settle = TimeSpan.FromMinutes(SettleMinutes),
            MaxConcurrentQueries = MaxConcurrentQueries,
            MaxConcurrentQueriesPerClass = MaxConcurrentQueriesPerClass,
            QueryTimeout = TimeSpan.FromSeconds(QueryTimeoutSeconds),
            TickBudget = TimeSpan.FromSeconds(TickBudgetSeconds),
            CatchUpHorizon = TimeSpan.FromHours(CatchUpHorizonHours),
            MaxWindowsPerJobPerTick = MaxWindowsPerJobPerTick,
            MaxStreamsPerProduct = MaxStreamsPerProduct,
        };
    }


    public sealed class BundledLogStoreConfig
    {
        // Comma-separated; each is a service logs-<class> of docker-compose.yml (profile product-logs).
        public string Classes { get; set; } = "short,long";

        // Comma-separated AccountID:ProjectID. Each class has one write login per tenant (BundledWriteLogin).
        public string Tenants { get; set; } = "0:0";

        // The address hosts write to; empty: https://<HSM_DOMAIN>.
        public string PublicUrl { get; set; } = string.Empty;
    }
}
