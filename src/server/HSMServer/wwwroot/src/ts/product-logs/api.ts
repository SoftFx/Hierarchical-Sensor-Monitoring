// The JSON actions of the product logs page (#2043, ProductLogsController). Every action answers the envelope of the REST
// surface: the DTO on success, {error, message, details} on a failure, where details maps a field key to its messages.
// Writes carry the antiforgery token of the page in the RequestVerificationToken header.

export interface ApiOk<T> {
    ok: true;
    status: number;
    data: T;
}

export interface ApiFail {
    ok: false;
    status: number;
    error: string;
    message: string;
    details: Record<string, string[]>;
}

export type ApiResult<T> = ApiOk<T> | ApiFail;

// The narrowing the page uses: the project compiles without strictNullChecks, where a boolean discriminant does not narrow.
export function failed<T>(result: ApiResult<T>): result is ApiFail {
    return result.ok === false;
}

export type Query = Record<string, string | number | boolean | null | undefined>;


// === The wire shapes the page reads (ProductLogsDtos.cs) ===

export interface ProductListItem {
    productId: string;
    productName: string;
    folderId: string | null;
    folderName: string | null;
    productType: string | null;
    logsInUse: boolean;
    unreadable: boolean;
}

export interface LogName {
    name: string;
    tenant: string | null;
    origin: string;
    addedAt: string | null;
    addedBy: string | null;
}

export interface LogSource {
    id?: string | null;
    kind: string;
    origin?: string | null;
    enabled?: boolean | null;
    module?: string | null;
    logKind?: string | null;
    path?: string | null;

    [field: string]: unknown;
}

export interface EffectiveSource {
    source: LogSource;
    fromProductType: boolean;
    implicit: boolean;
}

export interface ProductLogs {
    productId: string;
    productName: string;
    tenant: string | null;
    productType: string | null;
    names: LogName[];
    sources: LogSource[];
    disabledTypeSourceIds: string[];
    effectiveSources: EffectiveSource[];
    revision: number;
    productTypeRevision: number | null;
    unreadableRows?: string[];
}

export interface ProductType {
    name: string;
    description: string | null;
    sources: LogSource[];
    parsingRules?: ParsingRule[];
    maskingRules?: MaskingRule[];
    classRoutes?: ClassRoute[];
    defaultClass?: string | null;
    modules?: TypeModule[];
    parsings?: Parsing[];
    // The kinds the modules declare that are switched off on the type (#2118 part 5e): read on no product of the type.
    switchedOffKinds?: SwitchedOffKind[];
    revision: number;
    productIds: string[];
}

// A declared kind switched off on a type (LogSwitchedOffKindDto, #2118 part 5e).
export interface SwitchedOffKind {
    module: string;
    kind: string;
}

// The simple path (#2118): a type's tree module -> kind -> parsing, and a product's module table with its states.
export interface TypeKind {
    name: string;
    mask: string;
    parsing: string | null;
}

export interface TypeModule {
    name: string;
    kinds: TypeKind[];
}

export interface Parsing {
    name: string;
    startPattern: string | null;
    vrl: string | null;
}

export interface ModuleFolder {
    module: string;
    folder: string;
    origin?: string | null;
    // The host a collector reported the folder from (#2118, part 4); null: an administrator's row, or every host.
    host?: string | null;
}

export interface ModuleKindHost {
    host: string;
    state: string | null;
    detail: string | null;
}

export interface ModuleKindState {
    kind: string;
    sourceId: string;
    componentId: string | null;
    skipped: string | null;
    hosts: ModuleKindHost[];
    // 'type': a kind of the type's tree; 'application': a kind the module declared through its collector (#2118 part 5c).
    origin?: string | null;
    // The kind's own state (the row's state values) and detail.
    state?: string | null;
    detail?: string | null;
}

export interface ModuleLog {
    module: string;
    folder: string;
    origin: string;
    host: string | null;
    state: string;
    detail: string | null;
    kinds: ModuleKindState[];
    // The kinds the module declared through its collector with this reported row (#2118 part 5a), read from part 5c: each
    // one the type does not override or switch off is also in kinds, with origin 'application'.
    declaredKinds?: DeclaredKind[] | null;
}

// A kind a module declared through its collector (DeclaredLogKindDto): read-only on the page.
export interface DeclaredKind {
    name: string;
    mask: string;
    startPattern: string | null;
    vrl: string | null;
    // The type has a kind of the same name in the module: that kind is read instead (part 5c).
    overriddenByType?: boolean;
    // The type switched this kind off: it is read on no product of the type (part 5e).
    switchedOffByType?: boolean;
}

export interface ProductModuleLogs {
    productId: string;
    productName: string;
    productType: string | null;
    revision: number;
    modules: ModuleLog[];
}

// A step of a parsing rule (LogRuleStepDto): the kind decides which members apply. Members the page does not know are kept
// as they are, so a step edited as JSON keeps what the structured editor does not show.
export interface RuleStep {
    kind: string;
    parser?: string | null;
    field?: string | null;
    source?: string | null;
    value?: string | null;
    pattern?: string | null;
    format?: string | null;
    to?: string | null;
    values?: string[] | null;
    table?: Record<string, string> | null;

    [member: string]: unknown;
}

export interface ParsingRule {
    id?: string | null;
    module?: string | null;
    kind?: string | null;
    steps: RuleStep[];

    [member: string]: unknown;
}

export interface MaskingRule {
    id?: string | null;
    kind: string;
    tags?: number[] | null;
    keys?: string[] | null;
    pattern?: string | null;
    replacement?: string | null;

    [member: string]: unknown;
}

export interface ClassRoute {
    module?: string | null;
    kind?: string | null;
    class?: string | null;
}

export interface MaskingRules {
    rules: MaskingRule[];
    revision: number;
    unreadableRows?: string[];
}

export interface SensorAlert {
    operation: string;
    target: number;
}

export interface SensorDefinition {
    id?: string | null;
    name?: string | null;
    description?: string | null;
    filter?: string | null;
    stat?: string | null;
    field?: string | null;
    group?: string | null;
    periodMinutes?: number | null;
    windowMinutes?: number | null;
    unit?: string | null;
    alert?: SensorAlert | null;

    [member: string]: unknown;
}

export interface TypeSensors {
    productType: string;
    sensors: SensorDefinition[];
    revision: number;
    unchecked?: string[];
}

export interface SavedQuery {
    id?: string | null;
    name?: string | null;
    description?: string | null;
    language?: string | null;
    query?: string | null;

    [member: string]: unknown;
}

export interface TypeQueries {
    productType: string;
    queries: SavedQuery[];
    revision: number;
    unchecked?: string[];
}

export interface QueryLink {
    class: string;
    tenant: string;
    query: string;
    scope: string;
    path: string | null;
}

export interface ProductQueryLinks {
    productId: string;
    productType: string | null;
    queries: { id: string | null; name: string; links: QueryLink[] }[];
    unreadableRows?: string[];
}

export interface StoreClass {
    name: string;
    retentionDays: number | null;
    maxDisk: string | null;
    nameField: string;
    tenants?: { tenant: string; streamFields: string[] }[];
    // The last sample of the class's instance (step 8.6); null before the first.
    disk?: StoreDisk | null;
    // Only with ?hits=true.
    hits?: StoreHits | null;
}

export interface StoreDisk {
    sampledAt: string;
    available: boolean;
    status: string;
    freeBytes: number | null;
    totalBytes: number | null;
    storedBytes: number | null;
    readOnly: boolean;
}

export interface StoreHits {
    status: string;
    from: string;
    to: string;
    computedAt: string;
    oldestDay: string | null;
    totalLines: number;
    days: { day: string; lines: number }[];
    failures: string[];
}

// The volumes of the store over a window (LogVolumesDto, step 8.6). Names, modules and kinds are any text a writer
// to the store chose.
export interface LogVolumes {
    window: string;
    mode: string;
    classes: {
        name: string;
        status: string;
        from: string;
        to: string;
        computedAt: string;
        truncated: boolean;
        failures: string[];
        volumes: LogVolume[];
    }[];
}

export interface LogVolume {
    tenant: string;
    name: string;
    module: string;
    kind: string;
    lines: number;
    bytes: number;
    productId: string | null;
    productName: string | null;
}

// The hosts of every product (LogHostsListDto, step 8.6).
export interface LogHostsList {
    total: number;
    offset: number;
    limit: number;
    hosts: LogHostsItem[];
}

export interface LogHostsItem {
    productId: string;
    productName: string | null;
    host: string;
    platform: string | null;
    version: string | null;
    currentVersion: string | null;
    applied: boolean;
    state: string;
    configuration: string | null;
    problem: string | null;
    status: string | null;
    skippedSources: { sourceId: string; reason: string }[];
    sourceProblems: { componentId: string; sourceId: string | null; state: string; detail: string | null }[];
    // The host's line about its local Vector folder (#2118 part 8); null from an agent that sends none.
    localConfig: string | null;
    localConfigValid: boolean | null;
    lastSeen: string | null;
}

export interface LogStore {
    mode: string;
    readPath: string;
    defaultClass: string | null;
    classes: StoreClass[];
}

// Deletion by filter (#2043, step 8.7): LogDeletionDtos.cs. Filters, names, modules and kinds are text.
export interface LogDeletionRequest {
    productId?: string | null;
    name?: string | null;
    tenant?: string | null;
    storageClass?: string | null;
    module?: string | null;
    kind?: string | null;
    from?: string | null;
    to?: string | null;
    extra?: string | null;
}

export interface LogDeletionPreview {
    from: string;
    to: string;
    lines: number;
    tasks: LogDeletionTaskPreview[];
    // Null when nothing would be deleted or a task was not counted.
    confirmationToken: string | null;
    expiresAt: string | null;
}

export interface LogDeletionTaskPreview {
    storageClass: string;
    tenant: string;
    filter: string;
    status: string;
    lines: number;
    groups: { name: string | null; module: string | null; kind: string | null; lines: number }[];
    truncated: boolean;
}

export interface LogDeletionRun {
    tasks: { storageClass: string; tenant: string; filter: string; lines: number; taskId: string | null; status: string }[];
}

export interface LogDeletions {
    mode: string;
    classes: {
        storageClass: string;
        deletionAvailable: boolean;
        running: { taskId: string; tenants: string[]; filter: string; startedAt: string | null }[];
        failures: string[];
    }[];
    recent: { at: string; by: string; storageClass: string; tenant: string; taskId: string; lines: number; filter: string; running: boolean }[];
}

export interface HostRules {
    productId: string;
    revision: string;
    transforms: unknown;
}

// The rules preview (#2043, step 8.5): LogRulesPreviewDto. Every string in it is text from a line or a rule.
export interface RulesPreview {
    engine: string;
    approximate: boolean;
    productType: string;
    source: 'lines' | 'store';
    lines: PreviewLine[];
    ruleProblems: { kind: string; scope: string; id: string | null; problem: string }[];
    notPreviewed: number;
    deadlinePassed: boolean;
    store: { status: string; windowHours: number; skipped: number; failures: string[] } | null;
}

export interface PreviewLine {
    module: string | null;
    kind: string | null;
    product: string | null;
    host: string | null;
    message: string | null;
    fields: Record<string, unknown> | null;
    rules: { kind: string; scope: string; id: string | null; count: number }[];
    ruleFailed: string | null;
    maskingFailed: boolean;
    dropped: boolean;
    class: string | null;
    redactions: number;
    notes: string[];
}

export interface FolderTenant {
    folderId: string;
    tenant: string | null;
    isDefault: boolean;
    unreadableRows?: string[];
}

export interface HostSourceState {
    componentId: string | null;
    sourceId: string | null;
    state: string | null;
    detail: string | null;
    at: string | null;
}

export interface HostState {
    host: string;
    platform: string | null;
    version: string | null;
    applied: boolean;
    current: boolean;
    problem: string | null;
    status: string | null;
    at: string | null;
    sources: HostSourceState[];
}

// The host configuration of one platform (#2040, part W2): linux, then windows.
export interface HostPlatform {
    platform: string;
    state: string;
    version: string | null;
    reason: string | null;
    files: { name: string; version: string }[];
    sources: { sourceId: string; kind: string; fromProductType: boolean; componentId: string | null; file: string | null; skipped: string | null }[];
}

export interface ProductHosts {
    productId: string;
    platforms: HostPlatform[];
    hosts: HostState[];
}

export interface NameListItem {
    name: string;
    tenant: string | null;
    productId: string;
    productName: string | null;
    origin: string | null;
    orphaned: boolean;
}

export interface ReleasedNames {
    productId: string;
    released: string[];
}

export interface StoreNames {
    isConfigured: boolean;
    listedAt: string | null;
    names: { tenant: string; name: string; lines: number; productId: string | null }[];
}

export interface PageData {
    tab: string;
    productId: string | null;
    products: ProductListItem[];
    productTypes: string[];
    typeName: string | null;
    section: string | null;
    // The filters of the hosts tab (?platform=, ?state=); its product filter is productId.
    hostPlatform: string | null;
    hostState: string | null;
}


// === Calls ===

const Base = '/ProductLogs/';

// A relative path with every query value encoded; the only way the page builds a URL.
export function actionUrl(action: string, query?: Query): string {
    const parts = Object.entries(query ?? {})
        .filter(([, value]) => value !== null && value !== undefined)
        .map(([name, value]) => `${encodeURIComponent(name)}=${encodeURIComponent(String(value))}`);

    return Base + encodeURIComponent(action) + (parts.length > 0 ? '?' + parts.join('&') : '');
}

export function get<T>(action: string, query?: Query): Promise<ApiResult<T>> {
    return send<T>('GET', action, query);
}

export function post<T>(action: string, query?: Query, body?: unknown): Promise<ApiResult<T>> {
    return send<T>('POST', action, query, body ?? {});
}

function antiForgeryToken(): string {
    const input = document.querySelector<HTMLInputElement>('#productLogsPage input[name="__RequestVerificationToken"]');

    return input ? input.value : '';
}

async function send<T>(method: string, action: string, query?: Query, body?: unknown): Promise<ApiResult<T>> {
    const headers: Record<string, string> = { 'Accept': 'application/json' };

    if (method !== 'GET') {
        headers['Content-Type'] = 'application/json';
        headers['RequestVerificationToken'] = antiForgeryToken();
    }

    let response: Response;

    try {
        response = await fetch(actionUrl(action, query), {
            method,
            headers,
            credentials: 'same-origin',
            redirect: 'manual',
            body: body === undefined ? undefined : JSON.stringify(body),
        });
    }
    catch {
        return fail(0, 'network', 'The server cannot be reached.');
    }

    // A redirect is the login page of an ended session, never an answer of these actions.
    if (response.type === 'opaqueredirect' || response.status === 401)
        return fail(response.status, 'unauthorized', 'The session ended or you are no longer an administrator: reload the page.');

    const isJson = (response.headers.get('Content-Type') ?? '').includes('json');
    let payload: any = null;

    if (isJson) {
        try {
            payload = await response.json();
        }
        catch {
            payload = null;
        }
    }

    if (response.ok && isJson)
        return { ok: true, status: response.status, data: payload as T };

    if (response.ok)
        return fail(response.status, 'unexpected', 'The server answered something that is not JSON: reload the page.');

    return {
        ok: false,
        status: response.status,
        error: typeof payload?.error === 'string' ? payload.error : `http_${response.status}`,
        message: typeof payload?.message === 'string' ? payload.message : fallbackMessage(response.status),
        details: detailsOf(payload?.details),
    };
}

function fail(status: number, error: string, message: string): ApiFail {
    return { ok: false, status, error, message, details: {} };
}

function fallbackMessage(status: number): string {
    switch (status) {
        case 400: return 'The request was refused (the page may be stale: reload it).';
        case 403: return 'Product logs are administered by administrators only.';
        case 404: return 'Not found: it may have been deleted meanwhile.';
        default: return `The server answered ${status}.`;
    }
}

// details: {key: [messages]} on 400 and 422; on a 409 it may carry plain pointers, which are not field errors.
function detailsOf(details: unknown): Record<string, string[]> {
    const result: Record<string, string[]> = {};

    if (details === null || typeof details !== 'object')
        return result;

    for (const [key, value] of Object.entries(details as Record<string, unknown>)) {
        if (Array.isArray(value))
            result[key] = value.map(v => String(v));
    }

    return result;
}
