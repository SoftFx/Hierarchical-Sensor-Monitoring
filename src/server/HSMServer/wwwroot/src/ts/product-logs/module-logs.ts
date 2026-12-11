// The simple path of product logs (#2118), two tabs of the page:
// - "Logs of a product": the product's module table (Module | Log folder | Set by | State), the folder each module writes
//   its logs to, entered by an administrator (one folder on every host) or reported by the module through its collector
//   (#2118 part 4: per host, shown read-only and never sent by Save; an administrator's row of a module wins on every host;
//   part 5a: with the kinds its application declared, shown read-only; part 5c: read, each with its state, or marked
//   overridden where the type has a kind of the same name in the module; part 5e: or marked switched off on the type);
// - "Logs of a type": the type's tree module -> kind, and the kind editor (name, file mask, parsing with its start pattern
//   and VRL). A parsing is shared by the kinds that choose it; "New parsing" gives the kind its own copy. The kinds the
//   applications of the type's products declare are shown read-only with the origin "application" (part 5c); a kind set
//   here of the same module and name wins over them. Override (part 5d) copies a declared kind into the draft as such a kind;
//   Switch off (part 5e) puts it on the draft's list of switched-off kinds, read on no product of the type, and Switch on
//   takes it off again.
// Each Save writes the whole table or tree (with the type's switched-off kinds) with the revision it was read at; a
// concurrent change is refused (409).
// Both tabs also draw the rest of the first version as placeholders (placeholders.ts): disabled, marked, doing nothing.
// A row a module reported is not part of the draft: its Remove asks, then removes it on the server at once.

import { DeclaredKind, failed, get, ModuleFolder, ModuleKindHost, ModuleKindState, ModuleLog, PageData, Parsing, post, ProductLogs, ProductModuleLogs, ProductType, SwitchedOffKind, TypeKind, TypeModule } from './api';
import { reportFailure, showSummary } from './errors';
import { button, byId, cell, clear, el, noteRow, setText, show, whileSaving } from './dom';
import { NotInTheFirstVersion, notYet, notYetButton, notYetMark, originMark } from './placeholders';
import { loadShippingHosts } from './shipping-hosts';

export interface ModuleLogsTabs {
    loadProduct(): Promise<void>;
    loadType(): Promise<void>;
}

const StateNames: Record<string, string> = {
    noKinds: 'No kinds',
    notAllowed: 'Not allowed on this host',
    problem: 'Problem',
    notSent: 'Not sent',
    waiting: 'Waiting for hosts',
    read: 'Read',
};

const StateClasses: Record<string, string> = {
    noKinds: 'bg-secondary',
    notAllowed: 'bg-warning text-dark',
    problem: 'bg-danger',
    notSent: 'bg-secondary',
    waiting: 'bg-info text-dark',
    read: 'bg-success',
};

function stateBadge(state: string | null | undefined, detail: string | null | undefined): HTMLElement {
    const badge = el('span', { className: `badge ${StateClasses[state ?? ''] ?? 'bg-secondary'}`, text: StateNames[state ?? ''] ?? state ?? '' });

    if (detail)
        badge.title = detail;

    return badge;
}

// Who set a row: an administrator, or the module's application through its collector (#2118, part 4), from one host or,
// when the collector had no computer name, for every host.
function originName(origin: string | null | undefined, host?: string | null): string {
    if (origin !== 'collector')
        return 'Administrator';

    return host ? `Application (${host})` : 'Application (every host)';
}

function stateCell(state: ModuleLog | undefined): HTMLElement {
    const td = el('td');

    if (state) {
        td.appendChild(stateBadge(state.state, state.detail));

        if (state.detail)
            td.appendChild(el('div', { className: 'small text-muted', text: state.detail }));
    }
    else
        td.appendChild(el('span', { className: 'small text-muted', text: 'Not saved' }));

    return td;
}

function fillSelect(select: HTMLSelectElement, items: { value: string; text: string }[], selected: string | null, placeholder?: string): void {
    clear(select);

    if (placeholder !== undefined)
        select.appendChild(el('option', { text: placeholder, attrs: { value: '' } }));

    for (const item of items)
        select.appendChild(el('option', { text: item.text, attrs: { value: item.value } }));

    select.value = selected ?? '';
}

// === Placeholders of the first version (#2118): drawn disabled, they do nothing ===

function openLogsPlaceholder(): HTMLButtonElement {
    return notYetButton('Open logs', "Will open this module's lines in the log viewer.");
}

// The example row's Remove: the example is not stored, so there is nothing to remove.
function removeSamplePlaceholder(): HTMLButtonElement {
    return notYetButton('Remove', 'On a row a module reported, removes it (a host that is gone or renamed); the row comes back if the module reports again.',
        'btn btn-sm btn-outline-danger');
}

const ReportedRowComesBack = 'If the module reports its folder again, the row comes back.';

const TypeKindWins = 'A kind of the product type with the same module and kind name wins over the one the application declares.';

const OverriddenByType = "overridden by the type's kind";

// "Overridden by the type's kind": a declared kind the type's tree has a kind of the same name for, in the same module.
function overriddenMark(text: string = OverriddenByType): HTMLElement {
    return el('span', { className: 'badge bg-light text-dark border pl-declared-overridden', text,
        attrs: { title: `${TypeKindWins} The type's kind is read instead (its mask and parsing).` } });
}

const SwitchedOffOnType = 'switched off on the type';

// "Switched off": a declared kind the type switched off (#2118 part 5e), read on no product of the type.
function switchedOffMark(text: string = SwitchedOffOnType): HTMLElement {
    return el('span', { className: 'badge bg-light text-muted border pl-declared-switched-off', text,
        attrs: { title: 'The product type switched this kind off: it is read on no product of the type. Switch it on on "Logs of a type".' } });
}

// The kinds a module declared through its collector with its reported row (#2118 part 5a), read-only: each name and mask,
// its start pattern and VRL behind an expander. Read from part 5c: each shows its own state (from the row's kinds), or
// the mark that the type's kind of that name wins, or (part 5e) that the type switched it off. A row that is not read (an
// administrator's row of the module, the set-aside rule) says why in its own state.
function declaredKinds(row: ModuleLog): HTMLElement {
    const list = el('ul', { className: 'list-unstyled mb-0 ms-2' });

    for (const kind of row.declaredKinds ?? []) {
        const read = row.kinds.find(k => k.origin === 'application' && k.kind === kind.name);
        const item = el('li', { attrs: { 'data-pl-declared-kind': kind.name } },
            el('span', { className: 'fw-medium', text: kind.name }), ' ',
            el('code', { className: 'small', text: kind.mask }), ' ',
            kind.overriddenByType ? overriddenMark()
                : kind.switchedOffByType ? switchedOffMark()
                    : read?.state ? stateBadge(read.state, read.detail) : null);

        if (kind.startPattern || kind.vrl) {
            const details = el('details', { className: 'ms-2' }, el('summary', { className: 'small text-muted', text: 'Parsing' }));

            if (kind.startPattern)
                details.appendChild(el('div', { className: 'small' }, 'Start pattern: ', el('code', { text: kind.startPattern })));

            if (kind.vrl)
                details.appendChild(el('div', { className: 'small' }, 'VRL:', el('pre', { className: 'small mb-1 pl-declared-vrl', text: kind.vrl })));

            item.appendChild(details);
        }

        list.appendChild(item);
    }

    return el('div', { className: 'small mt-1 pl-declared-kinds', attrs: { 'data-pl-declared-kinds': '', title: TypeKindWins } },
        el('div', { className: 'text-muted', text: 'Kinds declared by the application' }),
        list);
}

function sampleReportedRow(): HTMLTableRowElement {
    const willDo = 'An example: a module whose application reports its folder and declares its kinds through its collector. '
        + 'Kinds declared by the application are shown on its row and read.';

    return notYet('tr', willDo, 'pl-not-yet-row',
        el('td', {},
            el('span', { text: 'Api' }), ' ', notYetMark('example'), ' ', notYetMark(),
            el('div', { className: 'small', text: 'kinds from the application: event, counters' })),
        cell('D:\\Logs\\Billing\\Api', 'font-monospace'),
        cell('Application'),
        cell('\u2014'),
        el('td', { className: 'text-nowrap' }, removeSamplePlaceholder(), ' ', openLogsPlaceholder()));
}

function countersPlaceholder(): HTMLElement {
    return notYet('div', 'Will count the lines of this kind read today, and those its parsing could not parse.', 'small pl-not-yet-counters',
        'lines today \u2014 \u00b7 unparsed lines \u2014 ', notYetMark());
}

// What an application's kind on the type's tree offers (#2118): Override (part 5d) copies it into the type's draft as a
// kind set here; Switch off (part 5e) puts it on the draft's list of switched-off kinds. A kind the tree already has a
// kind of the same name for is overridden: its Override and Switch off are disabled and say why. A switched-off kind
// offers Switch on only.
const OverrideTitle = "Adds this kind to the type's tree as a kind set here, with the mask, start pattern and VRL the application "
    + 'declares, to edit here. After Save it wins over the declared kind on every product of the type.';

const AlreadyOverridden = "The type's tree has a kind of this name in the module already: it wins over the declared kind.";

const SwitchOffTitle = 'Stops reading this kind on every product of the type, after Save. The application still declares it; Switch on reads it again '
    + 'where it stopped.';

const SwitchOffChangesNothing = "The type's tree has a kind of this name in the module: that kind is read instead of the declared one, so switching "
    + 'the declared one off changes nothing. To stop reading it, remove the kind from the tree.';

const SwitchOnTitle = 'Reads this kind again on the products of the type, after Save, where the hosts stopped.';

function switchOnButton(onSwitchOn: () => void): HTMLButtonElement {
    const switchOn = button('Switch on', 'btn btn-link btn-sm p-0', onSwitchOn, SwitchOnTitle);
    switchOn.setAttribute('data-pl-switch-on', '');

    return switchOn;
}

function applicationKindActions(overridden: boolean, switchedOff: boolean, onOverride: () => void, onSwitch: () => void): HTMLElement {
    if (switchedOff)
        return el('div', { className: 'd-flex flex-wrap gap-2 my-1 pl-kind-actions' }, switchOnButton(onSwitch));

    const override = button('Override', 'btn btn-link btn-sm p-0', onOverride, overridden ? AlreadyOverridden : OverrideTitle);
    override.setAttribute('data-pl-override', '');
    override.disabled = overridden;

    const switchOff = button('Switch off', 'btn btn-link btn-sm p-0', onSwitch, overridden ? SwitchOffChangesNothing : SwitchOffTitle);
    switchOff.setAttribute('data-pl-switch-off', '');
    switchOff.disabled = overridden;

    return el('div', { className: 'd-flex flex-wrap gap-2 my-1 pl-kind-actions' }, override, switchOff);
}

// A kind the applications of the type's products declare for one module (#2118 part 5c), as the type tab gathers it: its
// masks (one per distinct declaration), where it was declared (product and host), and its state on the product chosen in
// "State of".
interface DeclaredOnType {
    name: string;
    masks: Set<string>;
    // The first declaration met (mask, start pattern and VRL), the one Override copies, and the distinct declarations.
    first: DeclaredKind;
    declarations: Set<string>;
    where: Set<string>;
    // What the hosts report for the kind, over every row of the product chosen in "State of" (null: none chosen).
    hosts: ModuleKindHost[] | null;
}

function hostsOk(state: { hosts: ModuleKindHost[] } | null | undefined): string {
    return state ? `${state.hosts.filter(h => h.state === 'ok').length}/${state.hosts.length} hosts ok` : '';
}

const MaxWhere = 5;

// The base of a parsing name Override makes ("<module>-<kind>"): a parsing name is at most 64 characters, and
// uniqueParsingName may add " <n>".
const MaxMadeParsingName = 56;

// A kind an application declares, on the type's tree: read-only, with the origin "application". Where the tree has a kind
// of the same name in the module, it is marked overridden (the kind set here wins) and its Override and Switch off are
// disabled. A kind switched off on the type (in the draft) is greyed, marked "switched off", and offers Switch on.
function applicationKindItem(kind: DeclaredOnType, overridden: boolean, switchedOff: boolean, onOverride: () => void, onSwitch: () => void): HTMLElement {
    const off = switchedOff && !overridden;
    const where = [...kind.where];
    const shown = where.slice(0, MaxWhere).join(', ') + (where.length > MaxWhere ? ` and ${where.length - MaxWhere} more` : '');
    const hosts = overridden || off || !kind.hosts ? '' : hostsOk({ hosts: kind.hosts });
    // Declared differently on several rows: Override copies the first, to be edited here.
    const differs = !overridden && !off && kind.declarations.size > 1
        ? el('div', { className: 'small text-muted', attrs: { 'data-pl-override-first': '' },
            text: `declared in ${kind.declarations.size} ways: Override copies the first (mask ${kind.first.mask})` })
        : null;

    return el('li', { className: `mb-1${off ? ' pl-switched-off' : ''}`, attrs: { 'data-pl-application-kind': kind.name } },
        el('span', { text: kind.name }), originMark('application'),
        el('span', { className: 'text-muted ms-2', text: [...kind.masks].join(', ') }),
        overridden ? el('span', { className: 'ms-2' }, overriddenMark('overridden: set here wins')) : null,
        off ? el('span', { className: 'ms-2' }, switchedOffMark('switched off')) : null,
        hosts ? el('span', { className: 'text-muted ms-2', text: hosts }) : null,
        el('div', { className: 'small text-muted', text: `declared by ${shown}` }),
        differs,
        applicationKindActions(overridden, off, onOverride, onSwitch),
        overridden || off ? null : countersPlaceholder());
}

// The parts of the type's tree that come later: the modules only a product has, and Windows events (deferred by the owner
// past the first version).
function typePlaceholders(): HTMLElement {
    const windowsEvents = notYet('li', 'Will read the Windows event log of the hosts. The owner deferred it past the first version.', 'mb-1 pl-not-yet-node',
        el('span', { className: 'fw-medium', text: 'Windows events' }), ' ', notYetMark(NotInTheFirstVersion),
        el('ul', { className: 'list-unstyled ms-3 mb-1' }, el('li', {}, el('span', { text: 'system' }), ' ', notYetMark('example'))));

    const onlyOnAProduct = notYet('div', 'Will list the modules a product of the type reports or has entered on its page that this tree does not hold, '
        + 'for the product chosen in "State of".', 'mt-2 p-1 pl-not-yet-node',
        el('h6', { className: 'small fw-medium mb-1' }, 'Modules only on a product ', notYetMark()),
        el('ul', { className: 'list-unstyled mb-0' },
            el('li', {}, el('span', { text: 'Scheduler' }), ' ', notYetMark('example'),
                el('span', { className: 'ms-2', text: 'entered on the product, not in this tree' }))));

    return el('div', { attrs: { id: 'plKindNotYet' } },
        el('ul', { className: 'list-unstyled small mb-1' }, windowsEvents),
        onlyOnAProduct);
}

export function initModuleLogs(data: PageData): ModuleLogsTabs {
    return {
        loadProduct: initProductTab(data),
        loadType: initTypeTab(data),
    };
}


// === Logs of a product ===

function initProductTab(data: PageData): () => Promise<void> {
    const select = byId<HTMLSelectElement>('plModProductSelect');
    const empty = byId('plModEmpty');
    const pane = byId('plMod');
    const rowsBody = byId('plModRows');
    const summary = byId('plModSummary');
    const dirtyNote = byId('plModDirty');
    let productId: string | null = data.productId ?? null;
    let answer: ProductModuleLogs | null = null;
    let rows: (ModuleFolder & { state?: ModuleLog })[] = [];
    // The rows the modules reported through their collectors (#2118, part 4): shown, never written by Save.
    let reported: ModuleLog[] = [];
    let filled = false;

    function markDirty(dirty: boolean): void {
        show(dirtyNote, dirty);
    }

    function isDirty(): boolean {
        return !dirtyNote.classList.contains('d-none');
    }

    // Removes a row a module reported (#2118) on the server, after asking: it is not part of the draft, and Save never
    // sends it. An unsaved table stays as it is, checked at its next Save against the revision this removal left.
    async function removeReported(row: ModuleLog): Promise<void> {
        const id = productId;

        if (!id || !answer)
            return;

        const where = row.host ? `from host ${row.host}` : 'for every host';

        if (!window.confirm(`Remove the folder ${row.folder} that module ${row.module} reported ${where}?\n\n${ReportedRowComesBack}`))
            return;

        const body = { module: row.module, host: row.host, expectedRevision: answer.revision };
        const keepDraft = isDirty();

        await whileSaving(pane, async () => {
            const result = await post<ProductLogs>('RemoveReportedModuleFolder', { productId: id }, body);

            if (failed(result)) {
                reportFailure(pane, result, summary);
                return;
            }

            // Another product was opened meanwhile: its table is on the page now, and this product's draft is gone with it.
            if (productId !== id)
                return;

            await open(id, keepDraft ? result.data.revision : undefined);
        });
    }

    function render(): void {
        clear(rowsBody);

        if (rows.length === 0 && reported.length === 0)
            rowsBody.appendChild(noteRow('No module folder yet.', 5));

        rows.forEach((row, index) => {
            const module = el('input', { className: 'form-control form-control-sm', attrs: { placeholder: 'Api', 'data-error-key': `modules[${index}].module`, autocomplete: 'off' } });
            const folder = el('input', { className: 'form-control form-control-sm font-monospace', attrs: { placeholder: 'D:\\Logs\\Billing\\Api', 'data-error-key': `modules[${index}].folder`, autocomplete: 'off' } });
            module.value = row.module;
            folder.value = row.folder;
            module.addEventListener('input', () => { row.module = module.value; row.state = undefined; markDirty(true); });
            folder.addEventListener('input', () => { row.folder = folder.value; row.state = undefined; markDirty(true); });

            rowsBody.appendChild(el('tr', {},
                el('td', {}, module),
                el('td', {}, folder),
                cell(originName(row.origin)),
                stateCell(row.state),
                el('td', { className: 'text-nowrap' },
                    button('Remove', 'btn btn-sm btn-outline-danger', () => { rows.splice(index, 1); markDirty(true); render(); }),
                    ' ', openLogsPlaceholder())));
        });

        // Read-only: a reported row changes with the module's next report. Remove takes it away on the server at once.
        for (const row of reported)
            rowsBody.appendChild(el('tr', { attrs: { 'data-pl-reported': '' } },
                el('td', {}, row.module, row.declaredKinds?.length ? declaredKinds(row) : null),
                cell(row.folder, 'font-monospace'),
                cell(originName(row.origin, row.host)),
                stateCell(row),
                el('td', { className: 'text-nowrap' },
                    button('Remove', 'btn btn-sm btn-outline-danger', () => void removeReported(row),
                        `Remove this reported row (a host that is gone or renamed). ${ReportedRowComesBack}`),
                    ' ', openLogsPlaceholder())));

        // No module reported its folder: an example shows what such a row, with the kinds its application declares, will be.
        // Only over a table that was read: after a failed read nothing is known about the reported rows.
        if (answer && reported.length === 0)
            rowsBody.appendChild(sampleReportedRow());
    }

    // keepDraftAt: keep the unsaved administrator's rows, to be saved against this revision (after a reported row's removal).
    async function open(id: string | null, keepDraftAt?: number): Promise<void> {
        productId = id;
        show(summary, false);
        show(pane, !!id);
        show(empty, !id);

        if (!id)
            return;

        void loadShippingHosts(id, () => id === productId);

        const result = await get<ProductModuleLogs>('ProductModules', { productId: id });

        if (id !== productId)
            return;

        if (failed(result)) {
            reportFailure(pane, result, summary);
            answer = null;
            reported = [];

            // The removal went through, only the re-read failed: the unsaved rows stay; reopening the product reads it again.
            if (keepDraftAt === undefined)
                rows = [];

            render();
            return;
        }

        answer = result.data;
        setText(byId('plModProductName'), answer.productName);
        setText(byId('plModProductType'), answer.productType ?? '(none: no kinds, nothing is read)');
        reported = answer.modules.filter(m => m.origin === 'collector');

        if (keepDraftAt !== undefined) {
            answer.revision = keepDraftAt;
            render();
            return;
        }

        rows = answer.modules.filter(m => m.origin !== 'collector').map(m => ({ module: m.module, folder: m.folder, origin: m.origin, state: m }));
        markDirty(false);
        render();
    }

    byId('plModAdd').addEventListener('click', () => {
        rows.push({ module: '', folder: '', origin: 'administrator' });
        markDirty(true);
        render();
    });

    byId('plModSave').addEventListener('click', () => void whileSaving(pane, async () => {
        if (!productId || !answer)
            return;

        const body = { modules: rows.map(r => ({ module: r.module.trim(), folder: r.folder.trim() })), expectedRevision: answer.revision };
        const result = await post<unknown>('SetProductModules', { productId }, body);

        if (failed(result)) {
            reportFailure(pane, result, summary);
            return;
        }

        await open(productId);
    }));

    select.addEventListener('change', () => void open(select.value || null));

    // Reopening the tab keeps an unsaved table.
    return async () => {
        if (!dirtyNote.classList.contains('d-none'))
            return;

        if (!filled) {
            fillSelect(select, data.products.map(p => ({ value: p.productId, text: p.productName })), productId);
            filled = true;
        }

        await open(select.value || null);
    };
}


// === Logs of a type ===

function initTypeTab(data: PageData): () => Promise<void> {
    const typeSelect = byId<HTMLSelectElement>('plKindTypeSelect');
    const tree = byId('plKindTree');
    const stateOf = byId<HTMLSelectElement>('plKindStateOf');
    const modulesList = byId('plKindModules');
    const newModule = byId<HTMLInputElement>('plKindNewModule');
    const emptyNote = byId('plKindEmpty');
    const summary = byId('plKindSummary');
    const editor = byId('plKind');
    const saveBar = byId('plKindSaveBar');
    const dirtyNote = byId('plKindDirty');
    const name = byId<HTMLInputElement>('plKindName');
    const mask = byId<HTMLInputElement>('plKindMask');
    const parsingSelect = byId<HTMLSelectElement>('plKindParsing');
    const usedBy = byId('plKindUsedBy');
    const parsingFields = byId('plKindParsingFields');
    const parsingName = byId<HTMLInputElement>('plKindParsingName');
    const start = byId<HTMLInputElement>('plKindStart');
    const vrl = byId<HTMLTextAreaElement>('plKindVrl');
    let type: ProductType | null = null;
    let modules: TypeModule[] = [];
    let parsings: Parsing[] = [];
    let selected: { module: number; kind: number } | null = null;
    let states: Map<string, ModuleLog> = new Map();
    // The kinds the applications declare, per module and kind name (#2118 part 5c): of the product chosen in "State of",
    // or of every product of the type.
    let declared: Map<string, Map<string, DeclaredOnType>> = new Map();
    // The declared kinds switched off on the type (#2118 part 5e), in the draft: Save writes them with the tree.
    let switchedOff: SwitchedOffKind[] = [];
    let filled = false;

    // Drawn once: they do not depend on the type.
    byId('plKindNotYetBox').appendChild(typePlaceholders());
    byId('plKindCounters').appendChild(countersPlaceholder());

    function markDirty(dirty: boolean): void {
        show(dirtyNote, dirty);
    }

    function currentKind(): TypeKind | null {
        return selected ? modules[selected.module]?.kinds[selected.kind] ?? null : null;
    }

    function parsingOf(kind: TypeKind | null): Parsing | null {
        return kind?.parsing ? parsings.find(p => p.name === kind.parsing) ?? null : null;
    }

    function usersOf(parsing: string): number {
        return modules.reduce((sum, m) => sum + m.kinds.filter(k => k.parsing === parsing).length, 0);
    }

    function uniqueParsingName(base: string): string {
        for (let n = 1; ; n++) {
            const candidate = n === 1 ? base : `${base} ${n}`;

            if (!parsings.some(p => p.name === candidate))
                return candidate;
        }
    }

    function renderTree(): void {
        clear(modulesList);

        if (modules.length === 0)
            modulesList.appendChild(el('li', { className: 'text-muted', text: 'No module yet.' }));

        modules.forEach((module, m) => {
            const state = states.get(module.name);
            const kinds = el('ul', { className: 'list-unstyled ms-3 mb-1' });

            if (module.kinds.length === 0)
                kinds.appendChild(el('li', { className: 'text-muted', text: 'No kind: the module is not read.' }));

            module.kinds.forEach((kind, k) => {
                const active = selected?.module === m && selected?.kind === k;
                const kindState = state?.kinds.find(s => s.kind === kind.name && s.origin !== 'application');
                const hosts = hostsOk(kindState);

                kinds.appendChild(el('li', { className: 'mb-1' },
                    button(kind.name || '(unnamed)', `btn btn-link btn-sm p-0 ${active ? 'fw-bold' : ''}`, () => { selected = { module: m, kind: k }; renderAll(); }),
                    originMark('set here'),
                    el('span', { className: 'text-muted ms-2', text: kind.mask }),
                    hosts ? el('span', { className: 'text-muted ms-2', text: hosts }) : null,
                    countersPlaceholder()));
            });

            // The kinds the applications declare for this module; one of the name of a kind set here is overridden by it.
            for (const kind of declared.get(module.name)?.values() ?? [])
                kinds.appendChild(applicationKindItem(kind, module.kinds.some(k => k.name === kind.name), isSwitchedOff(module.name, kind.name),
                    () => override(module.name, kind), () => toggleSwitchedOff(module.name, kind.name)));

            modulesList.appendChild(el('li', { className: 'mb-1' },
                el('span', { className: 'fw-medium', text: module.name }),
                originMark('set here'), ' ',
                state ? stateBadge(state.state, state.detail) : null,
                button('+ Kind', 'btn btn-link btn-sm p-0 ms-2', () => {
                    module.kinds.push({ name: '', mask: '', parsing: null });
                    selected = { module: m, kind: module.kinds.length - 1 };
                    markDirty(true);
                    renderAll();
                }),
                button('Remove', 'btn btn-link btn-sm p-0 ms-2 text-danger', () => {
                    modules.splice(m, 1);
                    selected = null;
                    markDirty(true);
                    renderAll();
                }),
                kinds));
        });

        // A module only the applications declare kinds for: read-only, with the origin "application".
        for (const [name, moduleKinds] of declared) {
            if (modules.some(m => m.name === name))
                continue;

            const kinds = el('ul', { className: 'list-unstyled ms-3 mb-1' });

            for (const kind of moduleKinds.values())
                kinds.appendChild(applicationKindItem(kind, false, isSwitchedOff(name, kind.name), () => override(name, kind), () => toggleSwitchedOff(name, kind.name)));

            modulesList.appendChild(el('li', { className: 'mb-1', attrs: { 'data-pl-application-module': name } },
                el('span', { className: 'fw-medium', text: name }), originMark('application'), kinds));
        }

        // The switched-off kinds not drawn above: no product shown declares them now (the module may declare them later), or
        // the tree has a kind of the name, which wins anyway. Each can be switched on again.
        const others = switchedOff.filter(k => !shownSwitchedOff(k));

        if (others.length > 0)
            modulesList.appendChild(el('li', { className: 'mt-2', attrs: { 'data-pl-switched-off-others': '' } },
                el('div', { className: 'small text-muted', text: 'Also switched off (no product shown declares them now, or a kind set here of the name wins):' }),
                el('ul', { className: 'list-unstyled ms-3 mb-1' },
                    ...others.map(k => el('li', { className: 'pl-switched-off', attrs: { 'data-pl-switched-off-kind': `${k.module}/${k.kind}` } },
                        el('span', { text: `${k.module} / ${k.kind}` }), ' ', switchedOffMark('switched off'),
                        modules.some(m => m.name === k.module && m.kinds.some(x => x.name === k.kind))
                            ? el('span', { className: 'small text-muted ms-2', text: 'a kind set here of this name is read' })
                            : null,
                        el('div', { className: 'pl-kind-actions' }, switchOnButton(() => toggleSwitchedOff(k.module, k.kind))))))));
    }

    function isSwitchedOff(moduleName: string, kindName: string): boolean {
        return switchedOff.some(k => k.module === moduleName && k.kind === kindName);
    }

    // Whether a switched-off kind is drawn as a declared kind above: declared by a product shown and not overridden.
    function shownSwitchedOff(kind: SwitchedOffKind): boolean {
        return !!declared.get(kind.module)?.has(kind.kind)
            && !modules.some(m => m.name === kind.module && m.kinds.some(k => k.name === kind.kind));
    }

    // Switch off and Switch on (#2118 part 5e) change the draft only; Save writes the list with the tree.
    function toggleSwitchedOff(moduleName: string, kindName: string): void {
        switchedOff = isSwitchedOff(moduleName, kindName)
            ? switchedOff.filter(k => k.module !== moduleName || k.kind !== kindName)
            : [...switchedOff, { module: moduleName, kind: kindName }];
        markDirty(true);
        renderTree();
    }

    // Override (#2118 part 5d): the declared kind becomes a kind set here of the same module and name, in the draft, with
    // the declared mask, and its start pattern and VRL as its parsing: a parsing of the tree with the same start pattern
    // and VRL is reused, else one named "<module>-<kind>" is made. A module the tree lacks is added. Save writes it; the
    // kind set here then wins over the declared one on every product of the type (part 5c), under the same source ids.
    function override(moduleName: string, kind: DeclaredOnType): void {
        if (!type)
            return;

        let m = modules.findIndex(x => x.name === moduleName);

        if (m < 0) {
            modules.push({ name: moduleName, kinds: [] });
            m = modules.length - 1;
        }

        const module = modules[m];

        if (module.kinds.some(k => k.name === kind.name))
            return;

        const startPattern = kind.first.startPattern || null;
        const code = kind.first.vrl || null;
        let parsing: string | null = null;

        if (startPattern || code) {
            parsing = parsings.find(p => (p.startPattern || null) === startPattern && (p.vrl || null) === code)?.name ?? null;

            if (!parsing) {
                const made: Parsing = { name: uniqueParsingName(`${moduleName}-${kind.name}`.slice(0, MaxMadeParsingName).trim()), startPattern, vrl: code };
                parsings.push(made);
                parsing = made.name;
            }
        }

        module.kinds.push({ name: kind.name, mask: kind.first.mask, parsing });
        selected = { module: m, kind: module.kinds.length - 1 };
        markDirty(true);
        renderAll();
    }

    function renderEditor(): void {
        const kind = currentKind();
        show(editor, !!kind);
        show(emptyNote, !kind);

        if (!kind || !selected)
            return;

        setText(byId('plKindTitle'), `${modules[selected.module].name} / ${kind.name || '(new kind)'}`);
        name.value = kind.name;
        mask.value = kind.mask;
        fillSelect(parsingSelect, parsings.map(p => ({ value: p.name, text: p.name })), kind.parsing, '(no parsing: lines are stored as they are)');

        const parsing = parsingOf(kind);
        show(parsingFields, !!parsing);
        setText(usedBy, parsing ? `used by ${usersOf(parsing.name)} kind(s)` : '');

        if (parsing) {
            parsingName.value = parsing.name;
            start.value = parsing.startPattern ?? '';
            vrl.value = parsing.vrl ?? '';
        }
    }

    function renderAll(): void {
        renderTree();
        renderEditor();
    }

    name.addEventListener('input', () => {
        const kind = currentKind();

        if (kind) {
            kind.name = name.value;
            markDirty(true);
            renderTree();
        }
    });

    mask.addEventListener('input', () => {
        const kind = currentKind();

        if (kind) {
            kind.mask = mask.value;
            markDirty(true);
            renderTree();
        }
    });

    parsingSelect.addEventListener('change', () => {
        const kind = currentKind();

        if (kind) {
            kind.parsing = parsingSelect.value || null;
            markDirty(true);
            renderEditor();
        }
    });

    // The kind gets a parsing of its own: a copy of the one it had (or an empty one), so the other kinds keep theirs.
    byId('plKindNewParsing').addEventListener('click', () => {
        const kind = currentKind();

        if (!kind)
            return;

        const from = parsingOf(kind);
        const parsing: Parsing = { name: uniqueParsingName(kind.name || 'parsing'), startPattern: from?.startPattern ?? null, vrl: from?.vrl ?? '' };
        parsings.push(parsing);
        kind.parsing = parsing.name;
        markDirty(true);
        renderEditor();
    });

    // A rename follows into every kind that chose the parsing.
    parsingName.addEventListener('change', () => {
        const parsing = parsingOf(currentKind());
        const next = parsingName.value.trim();

        if (!parsing || !next || next === parsing.name)
            return;

        if (parsings.some(p => p.name === next)) {
            showSummary(summary, `A parsing named '${next}' exists already.`, []);
            parsingName.value = parsing.name;
            return;
        }

        for (const module of modules)
            for (const kind of module.kinds.filter(k => k.parsing === parsing.name))
                kind.parsing = next;

        parsing.name = next;
        markDirty(true);
        renderEditor();
    });

    start.addEventListener('input', () => {
        const parsing = parsingOf(currentKind());

        if (parsing) {
            parsing.startPattern = start.value || null;
            markDirty(true);
        }
    });

    vrl.addEventListener('input', () => {
        const parsing = parsingOf(currentKind());

        if (parsing) {
            parsing.vrl = vrl.value;
            markDirty(true);
        }
    });

    byId('plKindRemove').addEventListener('click', () => {
        if (!selected)
            return;

        modules[selected.module].kinds.splice(selected.kind, 1);
        selected = null;
        markDirty(true);
        renderAll();
    });

    byId('plKindAddModule').addEventListener('click', () => {
        const moduleName = newModule.value.trim();

        if (!moduleName)
            return;

        if (modules.some(m => m.name === moduleName)) {
            showSummary(summary, `The module '${moduleName}' is in the tree already.`, []);
            return;
        }

        modules.push({ name: moduleName, kinds: [] });
        newModule.value = '';
        markDirty(true);
        renderAll();
    });

    // The whole tree with the parsings some kind chose (a parsing no kind chooses is dropped) and the switched-off kinds.
    byId('plKindSave').addEventListener('click', () => void whileSaving([tree, editor, saveBar], async () => {
        if (!type)
            return;

        const used = new Set(modules.flatMap(m => m.kinds.map(k => k.parsing)).filter(p => !!p));
        const body = {
            modules: modules.map(m => ({ name: m.name, kinds: m.kinds.map(k => ({ name: k.name.trim(), mask: k.mask.trim(), parsing: k.parsing })) })),
            parsings: parsings.filter(p => used.has(p.name)),
            switchedOffKinds: switchedOff,
            expectedRevision: type.revision,
        };
        const result = await post<ProductType>('SetProductTypeModules', { name: type.name }, body);

        if (failed(result)) {
            reportFailure([tree, editor], result, summary);
            return;
        }

        apply(result.data);
    }));

    function apply(next: ProductType): void {
        type = next;
        modules = (next.modules ?? []).map(m => ({ name: m.name, kinds: m.kinds.map(k => ({ ...k })) }));
        parsings = (next.parsings ?? []).map(p => ({ ...p }));
        switchedOff = (next.switchedOffKinds ?? []).map(k => ({ ...k }));
        selected = null;
        show(summary, false);
        markDirty(false);

        const products = data.products.filter(p => next.productIds.includes(p.productId));
        const keep = products.some(p => p.productId === stateOf.value) ? stateOf.value : null;
        fillSelect(stateOf, products.map(p => ({ value: p.productId, text: p.productName })), keep, '(no product)');
        void loadStates();
        renderAll();
    }

    // The states of the product chosen in "State of", and the kinds the applications declare: of that product, or, with
    // none chosen, of every product of the type (#2118 part 5c).
    const StatesReadsAtOnce = 4;

    async function loadStates(): Promise<void> {
        const productId = stateOf.value;
        const typeName = type?.name;
        const products = productId ? [productId] : type?.productIds ?? [];
        states = new Map();
        declared = new Map();

        // At most a few reads at a time: a type may be shared by many products.
        const results: Awaited<ReturnType<typeof get<ProductModuleLogs>>>[] = [];
        for (let i = 0; i < products.length; i += StatesReadsAtOnce)
            results.push(...await Promise.all(products.slice(i, i + StatesReadsAtOnce).map(id => get<ProductModuleLogs>('ProductModules', { productId: id }))));

        if (productId !== stateOf.value || typeName !== type?.name)
            return;

        for (const result of results) {
            if (failed(result))
                continue;

            for (const module of result.data.modules) {
                if (productId && !states.has(module.module))
                    states.set(module.module, module);

                if (module.origin !== 'collector')
                    continue;

                const where = module.host ? `${result.data.productName} (${module.host})` : result.data.productName;

                // A row an administrator's row overrides, or one set aside for the module's per-host rows, is not sent and
                // has no kinds in its state; a row whose declared kinds are all switched off (part 5e) has none either, and
                // is "no kinds".
                const rowRead = module.kinds.length > 0 || module.state === 'noKinds';

                for (const kind of module.declaredKinds ?? []) {
                    // Only what the server reads, or would read but for the type's Switch off (part 5e).
                    if (!module.kinds.some(k => k.kind === kind.name) && !(kind.switchedOffByType && rowRead))
                        continue;

                    if (!declared.has(module.module))
                        declared.set(module.module, new Map());

                    const byName = declared.get(module.module)!;
                    const entry = byName.get(kind.name)
                        ?? { name: kind.name, masks: new Set<string>(), first: kind, declarations: new Set<string>(), where: new Set<string>(), hosts: productId ? [] : null };
                    entry.masks.add(kind.mask);
                    entry.declarations.add(JSON.stringify([kind.mask, kind.startPattern || null, kind.vrl || null]));
                    entry.where.add(where);
                    // Each host's row reads its own sources: the kind's hosts are those of all the rows that read it.
                    entry.hosts?.push(...(module.kinds.find(k => k.origin === 'application' && k.kind === kind.name)?.hosts ?? []));
                    byName.set(kind.name, entry);
                }
            }
        }

        renderTree();
    }

    async function openType(typeName: string | null): Promise<void> {
        show(tree, !!typeName);
        show(saveBar, !!typeName);
        show(summary, false);

        if (!typeName) {
            type = null;
            modules = [];
            parsings = [];
            switchedOff = [];
            selected = null;
            renderAll();
            return;
        }

        const result = await get<ProductType>('ProductType', { name: typeName });

        if (typeName !== typeSelect.value)
            return;

        if (failed(result)) {
            reportFailure(tree, result, summary);
            return;
        }

        apply(result.data);
    }

    typeSelect.addEventListener('change', () => void openType(typeSelect.value || null));
    stateOf.addEventListener('change', () => void loadStates());

    // Reopening the tab keeps an unsaved tree.
    return async () => {
        if (!dirtyNote.classList.contains('d-none'))
            return;

        if (!filled) {
            fillSelect(typeSelect, data.productTypes.map(t => ({ value: t, text: t })), data.typeName, '(choose a product type)');
            filled = true;
        }

        await openType(typeSelect.value || null);
    };
}
