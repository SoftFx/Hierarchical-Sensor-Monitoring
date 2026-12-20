using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Security.Claims;
using HSMServer.Model.ManagementApi.ProductLogs;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace HSMServer.Mcp
{
    /// <summary>
    /// The product-logs tools of the MCP surface (#2037): a thin rendering of
    /// <see cref="ProductLogsAdministrationService"/>, the engine the REST controller runs. Administrators only.
    /// </summary>
    // HSM configures Vector on the hosts from what these tools set; no log line passes through HSM. Every change is
    // journaled (kind productLogs). Expected failures surface as tool errors for the agent to correct.
    [McpServerToolType]
    public sealed class ProductLogsMcpTools
    {
        private const string Admin = " ADMIN tokens only.";

        private readonly ProductLogsAdministrationService _service;
        private readonly IHttpContextAccessor _http;


        public ProductLogsMcpTools(ProductLogsAdministrationService service, IHttpContextAccessor http)
        {
            _service = service;
            _http = http;
        }


        // === A product ===

        [McpServerTool(Name = "get_product_logs", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Gets the log model of a root product: its product type, its log names (its own name first: lines whose name field holds one of them belong to it) and its log sources, own and in effect." + Admin)]
        public ProductLogsDto GetProductLogs([Description("Root product id.")] Guid productId) =>
            McpToolErrors.Unwrap(_service.GetProduct(productId, User));

        [McpServerTool(Name = "set_product_log_type", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Sets the product type of a root product: its hosts then read the type's sources and run its masking, parsing and class rules. Empty: no type. From server 3.46.20 the product also reads the type's default container of each module it lists no containers of; a type whose default container names what one of the product's own container entries of another module names is refused (422 under productType)." + Admin)]
        public ProductLogsDto SetProductLogType(
            [Description("Root product id.")] Guid productId,
            [Description("Product type name (from list_log_product_types); empty for none.")] string productType = null) =>
            McpToolWriteErrors.Unwrap(_service.SetProductType(productId, new SetProductLogTypeRequestDto { ProductType = productType }, User));

        [McpServerTool(Name = "add_product_log_name", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Adds a log name to a root product: lines stored under that name belong to it (for example the name its logs were stored under before HSM). A name belongs to one product only; a name another product holds is refused." + Admin)]
        public ProductLogsDto AddProductLogName(
            [Description("Root product id.")] Guid productId,
            [Description("The log name.")] string name,
            [Description("The tenant the lines are in, 'AccountID:ProjectID'; omitted: the tenant of the product's folder.")] string tenant = null) =>
            McpToolWriteErrors.Unwrap(_service.AddLogName(productId, new AddLogNameRequestDto { Name = name, Tenant = tenant }, User));

        [McpServerTool(Name = "remove_product_log_name", ReadOnly = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
        [Description("Removes a log name of a root product (in every tenant when no tenant is given). The product's own name cannot be removed." + Admin)]
        public ProductLogsDto RemoveProductLogName(
            [Description("Root product id.")] Guid productId,
            [Description("The log name.")] string name,
            [Description("Only the entry of this tenant, 'AccountID:ProjectID'.")] string tenant = null) =>
            McpToolWriteErrors.Unwrap(_service.RemoveLogName(productId, name, tenant, User));

        [McpServerTool(Name = "get_product_log_modules", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("The module table of a root product (#2118): each module with its log folder, who set it (origin administrator, or collector with the host it reported from: null means every host; an administrator's row of a module is read instead of its collectors' rows: on the hosts readOnHosts names, or on every host when it is null) and its state (noKinds, notAllowed: a host refuses the folder because it is not under the host's readRoots, problem, notSent, waiting, read, or refused: a reported folder that is, holds or is in the conventional log folder, sent to no host), and each kind of it with what each host reports. A reported row also lists the kinds its module declared through its collector (declaredKinds: name, mask, startPattern, vrl, overriddenByType, switchedOffByType), read-only; each one the type does not override (a type kind of the same module and kind name wins) or switch off (switchedOffKinds of the type) is read and listed in kinds with origin application and its own state. containers: the containers of the product's modules as stored (module, name, prefix, enteredAt). containerModules (server 3.46.19): each module that reads containers (a module of the type with a container category, or one the product lists containers for) with its containers, its state (notSent with the reason when the type has no container category of it, the product lists no containers for it, every host is a Windows host or no host runs a Linux agent 0.18.18 or later; problem with the reason when a host runs an older agent or the module's source was left out; waiting, read) and its container category as its one kind, with what each host reports; from server 3.46.20 setBy says whether the containers are the product's (product) or its type's default container of the module (type), and default gives that default. The product's own entries of a module replace the default, they are not added to it: removing them (Reset to default) is a write of the module table without them." + Admin)]
        public ProductModuleLogsDto GetProductLogModules([Description("Root product id.")] Guid productId) =>
            McpToolErrors.Unwrap(_service.GetProductModules(productId, User));

        [McpServerTool(Name = "set_product_log_modules", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Replaces the module table of a root product (#2118): rows of a module name and its log folder (an absolute Linux folder such as /var/log/billing/api or a Windows one such as D:\\Logs\\Billing\\Api). A module is read through the kinds its product type names for it (set_log_product_type_modules); the host reads the folder only when it is under the host's own readRoots. Rows a collector reported (origin collector) are not written here: sent back, they are left out and kept as they are. From server 3.46.21 a row added for a module that reports from named hosts moves only the place: those hosts read the new folder and no file is read a second time (readOnHosts in get_product_log_modules); a row of any other module is read on every host, and removing it while the module reports from named hosts makes them read the type's files of the module again from the start. containers (server 3.46.18): the containers of the product's modules, each {module, name, prefix}: name a container name (letters, digits, '_', '.' or '-', starting with a letter or digit, up to 128, not only the digits and letters a-f), prefix true for every container whose name starts with it (default false: that name only); one container is read for one module, so the same name twice or a prefix covering another entry's name is refused, and from server 3.46.20 also an entry that names what the type's default container of another module the product lists no containers of names (422 under containers[i].name, naming the product, both modules and both entries; a collision the product already had does not block a write that keeps it); the entries of a module replace the type's default container of it; enteredAt is set by the server (kept while the name stays, switching prefix alone included); left out, the product keeps the ones it has; an empty list removes every one. They are read by the container category of the module in the product's type (readsFrom container in set_log_product_type_modules): from server 3.46.19 one docker_logs source per module on the Linux hosts whose agent is 0.18.18 or later (an exact name reads that container only), stamped with the module and the category's name and parsed by its parsing. Pass expectedRevision (revision from get_product_logs) to refuse a change made over a newer one." + Admin)]
        public ProductLogsDto SetProductLogModules(
            [Description("Root product id.")] Guid productId,
            [Description("The administrator's rows, replacing the current ones: module and folder.")] LogModuleFolderDto[] modules,
            [Description("The revision the product's log model was read at (from get_product_logs).")] long? expectedRevision = null,
            [Description("The containers of the product's modules, replacing the current ones: module, name, prefix; null keeps them.")] LogModuleContainerDto[] containers = null) =>
            McpToolWriteErrors.Unwrap(_service.SetProductModules(productId,
                new SetProductLogModulesRequestDto { Modules = modules, Containers = containers, ExpectedRevision = expectedRevision }, User));

        [McpServerTool(Name = "remove_reported_product_log_module", ReadOnly = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
        [Description("Removes a row of a root product's module table that a module's collector reported (origin collector in get_product_log_modules, #2118), for example the row of a host that is gone or renamed: the module's row reported from that host, or with no host its row for every host. Nothing removes such a row on its own. If the module reports its folder again, the row comes back. A row that does not exist is an error naming it. Pass expectedRevision (revision from get_product_log_modules) to refuse a change made over a newer one." + Admin)]
        public ProductLogsDto RemoveReportedProductLogModule(
            [Description("Root product id.")] Guid productId,
            [Description("The module of the reported row.")] string module,
            [Description("The host the row was reported from (any case); omitted: the module's row for every host.")] string host = null,
            [Description("The revision the product's log model was read at (from get_product_log_modules or get_product_logs).")] long? expectedRevision = null) =>
            McpToolWriteErrors.UnwrapNamingTheMissingPart(_service.RemoveReportedModuleFolder(productId,
                new RemoveReportedModuleFolderRequestDto { Module = module, Host = host, ExpectedRevision = expectedRevision }, User));

        [McpServerTool(Name = "set_product_log_sources", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Replaces the log sources of a root product: folders (path, include and exclude masks, deleteUploaded), Windows Event Log channels, journal units, containers. Kinds: 'folder', 'windowsEventLog', 'journal', 'containers'. A source with id 'convention:root' or 'convention:containers' changes or switches off a conventional source. An agent of another product that also ships this one reads the conventional root for it only when 'convention:root' is listed here. A Windows Event Log channel may be in one source only. Pass expectedRevision and expectedTypeRevision (revision and productTypeRevision from get_product_logs) to refuse a change made over a newer product or type." + Admin)]
        public ProductLogsDto SetProductLogSources(
            [Description("The product's own sources, replacing the current ones.")] LogSourceDto[] sources,
            [Description("Root product id.")] Guid productId,
            [Description("Ids of the product type's sources this product does not read.")] string[] disabledTypeSourceIds = null,
            [Description("The revision the product's log model was read at (from get_product_logs).")] long? expectedRevision = null,
            [Description("The revision of the product's type the disabled ids were chosen at (productTypeRevision from get_product_logs); omit for a product without a type.")] long? expectedTypeRevision = null) =>
            McpToolWriteErrors.Unwrap(_service.SetProductSources(productId, new SetProductLogSourcesRequestDto
            {
                Sources = sources,
                DisabledTypeSourceIds = disabledTypeSourceIds,
                ExpectedRevision = expectedRevision,
                ExpectedTypeRevision = expectedTypeRevision,
            }, User));

        [McpServerTool(Name = "move_product_log_sources_to_type", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Moves the own sources of a root product that has a product type (the convention entries excepted) into the type's sources, under the same ids, and takes them off the product: what to read has one owner, the type. The product's host configuration stays the same and its hosts keep their read positions; every other product of the type reads the moved sources from now on. Nothing to move changes nothing. A source id the type has already, or a Windows Event Log channel another product of the type reads, is refused. Pass expectedRevision and expectedTypeRevision (revision and productTypeRevision from get_product_logs) to refuse a move over a newer product or type." + Admin)]
        public ProductLogsDto MoveProductLogSourcesToType(
            [Description("Root product id.")] Guid productId,
            [Description("The revision the product's log model was read at (from get_product_logs).")] long? expectedRevision = null,
            [Description("The revision of the product's type (productTypeRevision from get_product_logs).")] long? expectedTypeRevision = null) =>
            McpToolWriteErrors.Unwrap(_service.MoveSourcesToType(productId,
                new MoveProductLogSourcesToTypeRequestDto { ExpectedRevision = expectedRevision, ExpectedTypeRevision = expectedTypeRevision }, User));

        [McpServerTool(Name = "make_log_product_type_from_product", ReadOnly = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
        [Description("Makes a product type from a root product without one: a new type of the given name takes the product's own sources (the convention entries excepted) under the same ids and becomes the product's type, in one write. The hosts keep their read positions; their lines carry the new product_type from then on. A product with a type, or a name taken, is refused. Parsing is set on the type afterwards (set_log_product_type_modules, set_log_product_type_rules). Pass expectedRevision (revision from get_product_logs) to refuse a change made over a newer one." + Admin)]
        public ProductLogsDto MakeLogProductTypeFromProduct(
            [Description("Root product id.")] Guid productId,
            [Description("The new type's name, \"<name> template\": always ends with \" template\"; before it letters of any alphabet, digits, spaces and - _ . , ( ); up to 64 in all.")] string name,
            [Description("What the products of the type are.")] string description = null,
            [Description("The revision the product's log model was read at (from get_product_logs).")] long? expectedRevision = null) =>
            McpToolWriteErrors.Unwrap(_service.MakeProductType(productId,
                new MakeLogProductTypeRequestDto { Name = name, Description = description, ExpectedRevision = expectedRevision }, User));

        [McpServerTool(Name = "get_product_log_host_rules", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Gets the Vector transforms the product's rules make for its hosts (masking first, then parsing, then the class routes) and their revision: what each host configuration of the product carries." + Admin)]
        public ProductLogHostRulesDto GetProductLogHostRules([Description("Root product id.")] Guid productId) =>
            McpToolErrors.Unwrap(_service.GetHostRules(productId, User));

        [McpServerTool(Name = "get_product_log_hosts", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Gets the host configurations of the product's agents, one per platform (linux, windows) in platforms[], each with its state, version, files and what became of each source (no write logins); the keys that fetched one since the server started, with the platform they fetched; and, per host and platform, the version it reports as applied or refused; shippingHosts[]: every host that ships the product, through its own agent or another product's, as applied, refused or waiting with a plain sentence and its last report." + Admin)]
        public ProductLogHostsDto GetProductLogHosts([Description("Root product id.")] Guid productId) =>
            McpToolErrors.Unwrap(_service.GetHosts(productId, User));

        [McpServerTool(Name = "get_product_log_sensors", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Gets the sensors from logs of a product: the streams found in its logs (posted under .logs/<module>/<kind>), and the jobs that read them, one per storage class and tenant, with the end of the last window each posted, its last error and next attempt. running is false while no log store is configured." + Admin)]
        public ProductLogSensorsDto GetProductLogSensors([Description("Root product id.")] Guid productId) =>
            McpToolErrors.Unwrap(_service.GetProductSensors(productId, User));


        // === Names of all products ===

        [McpServerTool(Name = "list_log_names", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Lists every log name and the product it belongs to, including the names deleted products left (orphaned: reserved until released)." + Admin)]
        public McpLogNamesResult ListLogNames([Description("Only the names deleted products left.")] bool orphaned = false) =>
            new() { Names = McpToolErrors.Unwrap(_service.GetLogNames(orphaned, User)) };

        [McpServerTool(Name = "release_orphaned_log_names", ReadOnly = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
        [Description("Releases the log names a deleted product left, so another product may take them. The next product that takes a name can read the old product's log lines until their retention ends (retentionDays of the classes in get_log_store, null when unknown)." + Admin)]
        public ReleasedLogNamesDto ReleaseOrphanedLogNames([Description("Id of the deleted product (from list_log_names with orphaned).")] Guid productId) =>
            McpToolWriteErrors.Unwrap(_service.ReleaseOrphanedNames(productId, User));

        [McpServerTool(Name = "list_store_log_names", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Lists the values of the name field the last hourly listing of the log store found, each with the product it belongs to; attach one that belongs to none with add_product_log_name. Empty while no store is configured." + Admin)]
        public StoreLogNamesDto ListStoreLogNames() => McpToolErrors.Unwrap(_service.GetStoreNames(User));


        [McpServerTool(Name = "get_log_store", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Gets the store of product logs as the server is set up for it: mode ('off', 'existing', 'bundled'), readPath (how readers outside HSM reach it: 'store', 'gate', 'none', 'off'), defaultClass, and each storage class with retentionDays, maxDisk (the disk its store may take, as set), its tenants with their streamFields and nameField. These are the settings: the store is not asked. No address, login or secret." + Admin)]
        public LogStoreDto GetLogStore() => McpToolErrors.Unwrap(_service.GetStore(User));

        [McpServerTool(Name = "list_log_hosts", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Lists the hosts of every product that report their host configuration: product, host, platform, the version reported and currentVersion (composed now for the platform), applied, state ('current', 'behind', 'notApplied', 'unknown'), the platform's configuration state, problem, the sources the configuration leaves out and lastSeen. Filtered and paged; total counts the rows the filters match." + Admin)]
        public LogHostsListDto ListLogHosts(
            [Description("Only the hosts of this root product.")] Guid? productId = null,
            [Description("'linux', 'windows' or 'unknown' (a version no platform's configuration has).")] string platform = null,
            [Description("'current', 'behind', 'notApplied' or 'unknown'.")] string state = null,
            [Description("Rows to skip.")] int offset = 0,
            [Description("Rows to return, 1 to 500 (default 100).")] int limit = ProductLogsAdministrationService.DefaultHostsPage) =>
            McpToolErrors.Unwrap(_service.GetLogHosts(productId, platform, state, offset, limit, User));


        // === Masking rules of all types ===

        [McpServerTool(Name = "get_log_masking_rules", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Gets the masking rules of all product types: they run first on every host, before anything leaves it." + Admin)]
        public LogMaskingRulesDto GetLogMaskingRules() => McpToolErrors.Unwrap(_service.GetMaskingRules(User));

        [McpServerTool(Name = "set_log_masking_rules", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Replaces the masking rules of all product types. Kinds: 'fixTags' (tags: FIX tag numbers whose values are masked), 'jsonKeys' (keys: JSON keys whose string values are masked), 'regex' (pattern and replacement, groups as ${1}). Pass expectedRevision (from get_log_masking_rules) to refuse a change made over newer rules." + Admin)]
        public LogMaskingRulesDto SetLogMaskingRules(
            [Description("The rules, replacing the current ones.")] LogMaskingRuleDto[] rules,
            [Description("The revision the rules were read at (from get_log_masking_rules).")] long? expectedRevision = null) =>
            McpToolWriteErrors.Unwrap(_service.SetMaskingRules(new SetLogMaskingRulesRequestDto { Rules = rules, ExpectedRevision = expectedRevision }, User));


        // === Product types ===

        [McpServerTool(Name = "list_log_product_types", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Lists the product types with their sources, rules and products." + Admin)]
        public McpLogProductTypesResult ListLogProductTypes() => new() { Types = McpToolErrors.Unwrap(_service.GetProductTypes(User)) };

        [McpServerTool(Name = "get_log_product_type", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Gets a product type with its sources, rules and products." + Admin)]
        public LogProductTypeDto GetLogProductType([Description("Product type name.")] string name) =>
            McpToolErrors.Unwrap(_service.GetProductType(name, User));

        [McpServerTool(Name = "create_log_product_type", ReadOnly = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
        [Description("Creates a product type: it names the log format of its products and carries their shared sources and rules." + Admin)]
        public LogProductTypeDto CreateLogProductType(
            [Description("Name, \"<name> template\": always ends with \" template\"; before it letters of any alphabet, digits, spaces and - _ . , ( ); up to 64 in all.")] string name,
            [Description("What the products of the type are.")] string description = null) =>
            McpToolWriteErrors.Unwrap(_service.CreateProductType(new CreateLogProductTypeRequestDto { Name = name, Description = description }, User));

        [McpServerTool(Name = "update_log_product_type", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Changes the description of a product type." + Admin)]
        public LogProductTypeDto UpdateLogProductType(
            [Description("Product type name.")] string name,
            [Description("The new description.")] string description) =>
            McpToolWriteErrors.Unwrap(_service.UpdateProductType(name, new UpdateLogProductTypeRequestDto { Description = description }, User));

        [McpServerTool(Name = "delete_log_product_type", ReadOnly = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
        [Description("Deletes a product type no product has." + Admin)]
        public McpLogProductTypeDeleted DeleteLogProductType([Description("Product type name.")] string name)
        {
            McpToolWriteErrors.Unwrap(_service.DeleteProductType(name, User));

            return new McpLogProductTypeDeleted { Name = name };
        }

        [McpServerTool(Name = "set_log_product_type_sources", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Replaces the log sources every product of the type reads (shapes as in set_product_log_sources). Pass expectedRevision (from get_log_product_type) to refuse a change made over a newer type." + Admin)]
        public LogProductTypeDto SetLogProductTypeSources(
            [Description("Product type name.")] string name,
            [Description("The type's sources, replacing the current ones.")] LogSourceDto[] sources,
            [Description("The revision the type was read at (from get_log_product_type).")] long? expectedRevision = null) =>
            McpToolWriteErrors.Unwrap(_service.SetProductTypeSources(name,
                new SetLogProductTypeSourcesRequestDto { Sources = sources, ExpectedRevision = expectedRevision }, User));

        [McpServerTool(Name = "set_log_product_type_modules", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Replaces the tree of a product type (#2118): modules, each with kinds (name: the value of the field kind; mask: a file mask under the module's folder that names .log or .csv files, such as '* Info.log' or 'Core\\*.log'; parsing: the name of one of the parsings, or null; readsFrom: 'files', the default, or 'container' (server 3.46.18): the module's containers each product names (containers in set_product_log_modules), no mask (one given is not kept), at most one per module, listed after the module's file kinds; from server 3.46.19 read on every product of the type that lists containers for the module, on Linux hosts whose agent is 0.18.18 or later, its parsing's VRL included and its start pattern not yet), or 'systemLog' (server 3.46.27): the computer's own log, the whole journal on Linux and the Event Log channels System and Application on Windows, no mask, the module's only kind, one such module per type, no folder; read once per host, in the product of the host's agent (Linux agent 0.21.0, Windows agent 0.11.0 or later), when the host's administrator allows it (sudo hsm-linux-probe-logs --allow-system-log; hsm-agent.exe --allow-system-log), and left out on Windows while another source of the product reads System or Application; and the parsings (name, startPattern, vrl). The VRL runs on the lines of the kinds that choose it, after the masking; product, product_type, host and module are set again after it, kind as it leaves it. It is checked against the agents' deny-list; whether it compiles is checked by each host, which keeps its last good configuration when it does not. defaultContainer (server 3.46.20): on a module with a container category, the container read on every product of the type that lists no containers of the module, {name, prefix} as an entry of containers in set_product_log_modules; left out (null), the module keeps the default it has; {} (no name) removes it; enteredAt is set by the server (kept while the module keeps the name, new when the name is added, changed or moved from another module); the defaults of two modules may not name the same containers, and a default that names what a product's own entry of another module names is refused (422 under modules[i].defaultContainer.name naming the product) unless the product already had that collision. folder (server 3.46.23): on a module that reads files, the folder its masks are under, inside the one the module reports through its collector ('logs', 'logs/app'; never absolute; the kinds the module declares are then not read); left out (null), the module keeps the folder it has; an empty text removes it (the reported folder itself). switchedOffKinds (#2118 part 5e): the kinds the modules declare through their collectors that are read on no product of the type, each {module, kind}; a type kind of the same module and kind name wins anyway; left out, the type keeps the ones it has (get_log_product_type answers them); an empty list switches every one on again. Pass expectedRevision (from get_log_product_type) to refuse a change made over a newer type." + Admin)]
        public LogProductTypeDto SetLogProductTypeModules(
            [Description("Product type name.")] string name,
            [Description("The modules with their kinds, replacing the current ones.")] LogTypeModuleDto[] modules = null,
            [Description("The parsings the kinds choose by name.")] LogParsingDto[] parsings = null,
            [Description("The revision the type was read at (from get_log_product_type).")] long? expectedRevision = null,
            [Description("The declared kinds switched off on the type, replacing the current ones; null keeps them.")] LogSwitchedOffKindDto[] switchedOffKinds = null) =>
            McpToolWriteErrors.Unwrap(_service.SetProductTypeModules(name,
                new SetLogProductTypeModulesRequestDto { Modules = modules, Parsings = parsings, SwitchedOffKinds = switchedOffKinds, ExpectedRevision = expectedRevision }, User));

        [McpServerTool(Name = "set_log_product_type_rules", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Replaces the rules of a product type as a whole. Masking rules as in set_log_masking_rules. A parsing rule has module and kind globs (* and ?) and steps: 'parse' (parser 'regex' with named groups, 'json', 'logfmt', 'keyValue'), 'set' (field to value, or from source, or through a table), 'rename' (source to field), 'convert' (field to 'upper', 'lower', 'integer', 'float', 'boolean'), 'timestamp' (source parsed with format into the time), 'drop' (field one of values: the line is not kept). Class routes pick the storage class per module and kind; defaultClass for the rest. No rule may write product, product_type, host, module, kind, message or another reserved field. A refused set leaves the previous one in force; pass expectedRevision to refuse a change made over a newer set." + Admin)]
        public LogProductTypeDto SetLogProductTypeRules(
            [Description("Product type name.")] string name,
            [Description("Parsing rules.")] LogParsingRuleDto[] parsingRules = null,
            [Description("Masking rules of this type.")] LogMaskingRuleDto[] maskingRules = null,
            [Description("Class routes, first match wins.")] LogClassRouteDto[] classRoutes = null,
            [Description("The storage class of lines no route picks.")] string defaultClass = null,
            [Description("The revision the rules were read at (from get_log_product_type).")] long? expectedRevision = null) =>
            McpToolWriteErrors.Unwrap(_service.SetProductTypeRules(name, new SetLogProductTypeRulesRequestDto
            {
                ParsingRules = parsingRules,
                MaskingRules = maskingRules,
                ClassRoutes = classRoutes,
                DefaultClass = defaultClass,
                ExpectedRevision = expectedRevision,
            }, User));


        // === Folder tenants ===

        [McpServerTool(Name = "get_folder_log_tenant", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Gets the log store tenant ('AccountID:ProjectID') of a folder's products." + Admin)]
        public FolderLogTenantDto GetFolderLogTenant([Description("Folder id.")] Guid folderId) =>
            McpToolErrors.Unwrap(_service.GetFolderTenant(folderId, User));

        [McpServerTool(Name = "set_folder_log_tenant", ReadOnly = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
        [Description("Sets the log store tenant of a folder's products; empty: the shared default. Refused once a product of the folder has logs in use: stored lines cannot move to another tenant." + Admin)]
        public FolderLogTenantDto SetFolderLogTenant(
            [Description("Folder id.")] Guid folderId,
            [Description("'AccountID:ProjectID', or empty for the shared default.")] string tenant = null) =>
            McpToolWriteErrors.Unwrap(_service.SetFolderTenant(folderId, new SetFolderLogTenantRequestDto { Tenant = tenant }, User));


        private ClaimsPrincipal User => McpToolContext.UserOf(_http);
    }


    [Description("The log names and the products they belong to.")]
    public sealed record McpLogNamesResult
    {
        public IReadOnlyList<LogNameListItemDto> Names { get; init; }
    }


    [Description("The product types.")]
    public sealed record McpLogProductTypesResult
    {
        public IReadOnlyList<LogProductTypeDto> Types { get; init; }
    }


    [Description("The product type was deleted.")]
    public sealed record McpLogProductTypeDeleted
    {
        public string Name { get; init; }
    }
}
