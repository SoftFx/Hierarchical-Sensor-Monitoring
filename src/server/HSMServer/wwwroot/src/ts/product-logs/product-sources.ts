// The product's effective sources on the two simple tabs (#2118, owner 2026-12-12): on the field host every log is read
// through the product's own sources (journal units, containers, /var/log, the conventional root), set on the hidden
// Products tab. The simple tabs show them read-only, in the prototype's shape: grouped by module, each source a kind of
// its module with what it reads, who set it and one state from the hosts' last reports. Display only: the same reads the
// Products tab makes (Product, Hosts), nothing is written.
// A source that names no module of its own (the conventional root, the containers convention, a source with an empty
// module) belongs to the product's default module, named after the product (owner, 2026-12-12: "a product without modules
// has one default module"). That is how the page groups what exists; nothing stored changes.

import { LogSource, ProductHosts, ProductLogs } from './api';
import { el } from './dom';

export interface SourceHostState {
    host: string;
    state: string | null;
    detail: string | null;
}

// The state of a source: read, problem, notAllowed, applied (by another product's agent), waiting, notSent or off;
// worded as the module rows' states are.
export interface SourceState {
    state: string;
    detail: string | null;
    hosts: SourceHostState[];
}

export interface SourceRow {
    id: string;
    // The kind the source's lines get, as the page names it (the source's log kind, or a name for a convention).
    kind: string;
    from: 'own' | 'type' | 'convention';
    source: LogSource;
    state: SourceState;
}

export interface SourceGroup {
    module: string;
    defaultModule: boolean;
    rows: SourceRow[];
}

export const DefaultModuleTitle = "The product's default module: the sources that name no module of their own (the conventional folder, "
    + 'the containers) are read under it. The page only groups them so; nothing is stored under this name.';

const ConventionKinds: Record<string, string> = {
    'convention:root': 'conventional folder',
    'convention:containers': 'containers',
};

// The conventional root as the agents resolve it (aicontext/features/server/product-logs/feature.md, the host configuration).
const ConventionalRoot = '/var/log/hsm';
const ConventionalRootTitle = 'The conventional log folder: /var/log/hsm on Linux, %ProgramData%\\HSM\\logs on Windows. '
    + 'The module and the kind of a line are the two folders under it.';

// A source of the module-folder path (one per module folder and kind) is a row of the module table already: its id holds
// a '/' (LogSource.ModuleSourceId), which no written source id has.
function isModuleSource(source: LogSource): boolean {
    return !!source.id && source.id.includes('/');
}

function list(source: LogSource, field: string): string[] {
    const value = source[field];

    return Array.isArray(value) ? value.map(v => String(v)) : [];
}

function kindOf(source: LogSource): string {
    return ConventionKinds[source.id ?? ''] ?? (source.logKind || source.kind);
}

// The worst of what the hosts report for the source, else what the server composed for it: the rules of a module row's
// state (ModuleLogStates), read from the same Hosts answer the hosts card reads.
export function sourceState(source: LogSource, hosts: ProductHosts | null): SourceState {
    if (source.enabled === false)
        return { state: 'off', detail: 'Switched off for this product.', hosts: [] };

    if (!hosts)
        return { state: 'notSent', detail: "The product's hosts could not be read.", hosts: [] };

    const reports: SourceHostState[] = (hosts.hosts ?? []).flatMap(host => host.sources
        .filter(s => s.sourceId === source.id)
        .map(s => ({ host: host.name ?? host.host, state: s.state, detail: s.detail })));

    if (reports.length > 0) {
        const bad = reports.filter(r => r.state !== 'ok');

        if (bad.length === 0)
            return { state: 'read', detail: `${reports.length}/${reports.length} hosts ok`, hosts: reports };

        return {
            state: bad.some(r => r.detail?.includes('readRoots')) ? 'notAllowed' : 'problem',
            detail: bad.map(r => `${r.host}: ${r.state ?? 'unknown'}${r.detail ? ` (${r.detail})` : ''}`).join('; '),
            hosts: reports,
        };
    }

    const composed = (hosts.platforms ?? []).filter(p => p.state === 'composed');
    const entries = composed.flatMap(p => p.sources.filter(s => s.sourceId === source.id).map(s => ({ platform: p.platform, skipped: s.skipped })));

    if (entries.some(e => !e.skipped)) {
        // A host that ships several products (#2118 part 6c): another product's agent applies this product's configuration,
        // but reports a state per source for its own product only. Its row says it applied; that is all that is known.
        const own = new Set((hosts.hosts ?? []).map(host => host.name ?? host.host));
        const through = (hosts.shippingHosts ?? []).filter(host => host.state === 'applied' && !own.has(host.host ?? ''));

        if (through.length > 0)
            return {
                state: 'applied',
                detail: `Applied on ${through.map(host => host.host ?? 'an unnamed host').join(', ')} by another product's agent, which reports no state per source for this product.`,
                hosts: [],
            };

        return { state: 'waiting', detail: 'Sent to the hosts; no host reports it yet.', hosts: [] };
    }

    if (entries.length > 0)
        return { state: 'notSent', detail: entries.map(e => `${e.platform}: ${e.skipped}`).join(' '), hosts: [] };

    return { state: 'notSent', detail: (hosts.platforms ?? []).map(p => p.reason).find(r => !!r) ?? 'Not in the host configuration.', hosts: [] };
}

// The product's effective sources but the module-folder ones, grouped by module: the default module first, then the others
// in the order the sources come (the product's own, then its type's).
export function sourceGroups(product: ProductLogs, hosts: ProductHosts | null): SourceGroup[] {
    const groups = new Map<string, SourceGroup>();
    const defaultGroup: SourceGroup = { module: product.productName, defaultModule: true, rows: [] };

    for (const effective of product.effectiveSources ?? []) {
        const source = effective.source;

        if (isModuleSource(source))
            continue;

        const row: SourceRow = {
            id: source.id ?? '',
            kind: kindOf(source),
            from: effective.implicit || source.origin === 'convention' ? 'convention' : effective.fromProductType ? 'type' : 'own',
            source,
            state: sourceState(source, hosts),
        };
        const module = source.module?.trim();

        if (!module) {
            defaultGroup.rows.push(row);
            continue;
        }

        if (!groups.has(module))
            groups.set(module, { module, defaultModule: false, rows: [] });

        groups.get(module)!.rows.push(row);
    }

    return [...(defaultGroup.rows.length > 0 ? [defaultGroup] : []), ...groups.values()];
}

export function setByText(row: SourceRow): string {
    return row.from === 'convention' ? 'HSM convention' : 'On the server';
}

export function setByTitle(row: SourceRow, productType: string | null): string {
    switch (row.from) {
        case 'convention':
            return "An HSM convention: read without a setting once the collection of the product's logs is set up.";
        case 'type':
            return `A source of the product type ${productType ?? ''}, set on the server (Logs of a type).`;
        default:
            return 'A source of this product, set on the server (Logs of a type).';
    }
}

const MaxListed = 3;

// A list in a compact, muted form: the first few, then "+N" with the whole list in the title.
function compactList(items: string[], empty: string, max: number): HTMLElement {
    if (items.length === 0)
        return el('span', { className: 'pl-source-list', text: empty });

    const shown = items.slice(0, max).join(', ');
    const node = el('span', { className: 'pl-source-list font-monospace', text: items.length > max ? `${shown} +${items.length - max}` : shown });

    if (items.length > max)
        node.title = items.join(', ');

    return node;
}

// What a source reads, for the "Log folder" cell and the category card: a folder and its masks, units, containers or
// channels. Its label says what the value is.
export function readsOf(source: LogSource): { label: string; path: string | null; pathTitle: string | null; items: string[]; empty: string } {
    switch (source.kind) {
        case 'folder':
            return source.id === 'convention:root' && !source.path
                ? { label: 'Files to read', path: ConventionalRoot, pathTitle: ConventionalRootTitle, items: list(source, 'include'), empty: '' }
                : { label: 'Files to read', path: source.path ?? '', pathTitle: null, items: list(source, 'include'), empty: '' };
        case 'journal':
            return { label: 'Journal units', path: null, pathTitle: null, items: list(source, 'units'), empty: 'every unit' };
        case 'containers':
            return { label: 'Containers', path: null, pathTitle: null, items: list(source, 'includeNames'), empty: 'all containers' };
        case 'windowsEventLog':
            return { label: 'Event Log channels', path: null, pathTitle: null, items: list(source, 'channels'), empty: '' };
        default:
            return { label: 'Reads', path: null, pathTitle: null, items: [], empty: '' };
    }
}

// `max`: how many items of a list are shown before "+N" (the card of a category shows them all).
export function readsNode(source: LogSource, max: number = MaxListed): HTMLElement {
    const reads = readsOf(source);
    const node = el('span', { className: 'pl-source-reads' });

    if (reads.path !== null) {
        const path = el('span', { className: 'pl-path', text: reads.path });

        if (reads.pathTitle)
            path.title = reads.pathTitle;

        node.append(path);

        if (reads.items.length > 0)
            node.append(' ', compactList(reads.items, '', max));

        return node;
    }

    node.append(compactList(reads.items, reads.empty, max));

    return node;
}
