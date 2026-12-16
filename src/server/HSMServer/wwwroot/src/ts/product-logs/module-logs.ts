// The simple path of product logs (#2118), two tabs of the page, laid out as the owner's prototype of 2026-12-08:
// - "Logs of a product": the product chosen in the header, its product type, and the module table in one card (Module |
//   Where the logs are | State, mockup v3 of 2026-12-15: each module's root folder and containers, where.ts), one row per
//   module: the folder it reported through its collector (#2118 part 4: per host, shown read-only), which Change replaces
//   with a folder entered here (one folder, read on the hosts that report the module, else on every host) and Reset brings
//   back (owner, 2026-12-15);
//   part 5a: with the kinds its application declared, shown read-only;
//   part 5c: read, each with its state, or marked overridden where the type has a kind of the same name in the module;
//   part 5e: or marked switched off on the type); then the card of the hosts that ship the product's logs.
// - "Logs of a type": the type chosen in the header, the tree module -> category (kind) in one card, each category with one
//   state, and the card of the chosen category: a category set here is edited (name, file mask, parsing with its start
//   pattern and VRL); one the applications of the type's products declare is shown read-only with Override (part 5d: copies
//   it into the draft as a category set here, which wins over it) and Switch off (part 5e: puts it on the draft's list of
//   switched-off kinds, read on no product of the type; Switch on takes it off again). A parsing is shared by the
//   categories that choose it; "New parsing" gives one its own copy.
// Each Save writes the whole table or tree (with the type's switched-off kinds) with the revision it was read at; a
// concurrent change is refused (409).
// Each tab does one thing at a time (oneAtATime): while it reads a selection or writes, all of it is disabled until the
// answer is shown. Only the states of "State of" and the "Applied on" count are read beside a usable tab (loadStates).
// Both tabs also draw the rest of the first version as placeholders (placeholders.ts): disabled, marked, doing nothing.
// A row a module reported is not part of the draft: its Remove asks, then removes it on the server at once.
// Two small controls keep within reach what the hidden tabs held and the simple path needs (#2118, owner 2026-12-12):
// giving the product its type, and creating a product type; both call the actions those tabs call.
// What to read and how to parse it has one owner (owner, 2026-12-13): the type when the product has one, else the product.
// "Logs of a type" is its one editor: for a type, its tree and its sources (journal units, containers, folders) as
// categories edited in a card (source-card.ts); for a product without a type (picked under "Products without a type"),
// the product's own sources the same way, with "Make a type from this product". A product with a type that still has own
// sources is told so, with "Move to the type", instead of mixing them in. The conventions (the conventional folder, the
// containers convention) are the product's: read-only in its default module, named after the product. "Logs of a product"
// only says where the module folders are (and the conventional folder), with the hosts card.

import { ApiResult, DeclaredKind, failed, get, LogSource, ModuleContainer, ModuleKindHost, ModuleKindState, ModuleLog, PageData, Parsing, post, ProductHosts, ProductLogs, ProductModuleContainers, ProductModuleLogs, ProductType, SwitchedOffKind, TypeKind, TypeModule } from './api';
import { clearErrors, reportFailure, showRetry, showSummary } from './errors';
import { button, byId, clear, el, noteRow, oneAtATime, setText, show } from './dom';
import { appMarker, notYet, notYetButton, notYetMark } from './placeholders';
import { loadShippingHosts } from './shipping-hosts';
import { DefaultModuleTitle, readsNode, setByText, setByTitle, SourceGroup, SourceRow, SourceState, sourceGroups, sourceState } from './product-sources';
import { newSource, sourceCard } from './source-card';
import { containerChip, ContainerEntry, defaultMark, EffectiveRule, entryOf, hereMark, kindBlock, matchSelect, pathNode, readsList, reportedMark } from './where';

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
    applied: 'Applied',
    read: 'Read',
    refused: 'Refused',
    off: 'Switched off',
};

// The colour of a state, as the prototype draws it: green (Bootstrap's text-success) when it is read, red (text-danger)
// when a host refuses it or reports a problem, or it is not sent because the product's host configuration is refused;
// muted for the rest (not sent by the server's choice, such as no log store; waiting; no kinds; switched off; unknown).
// Display only: which state it is stays the server's.
type Tone = 'good' | 'bad' | 'muted';

const ToneClasses: Record<Tone, string> = { good: 'text-success', bad: 'text-danger', muted: 'text-body-secondary' };

// `refused`: the reasons the product's host configuration is refused for (refusedReasons): a "Not sent" that gives one
// of them failed.
function stateTone(state: string | null | undefined, detail: string | null | undefined, refused: readonly string[]): Tone {
    switch (state) {
        case 'read':
        case 'ok':
            return 'good';
        case 'problem':
        case 'refused':
        case 'notAllowed':
            return 'bad';
        case 'notSent':
            return detail && refused.includes(detail) ? 'bad' : 'muted';
        default:
            return 'muted';
    }
}

// What a product's hosts report for a kind or a source: green when every host reports ok, red when one reports another
// state, muted while none reports (or what they report is unknown).
function hostsTone(hosts: readonly { state: string | null }[]): Tone {
    if (hosts.length > 0 && hosts.every(h => h.state === 'ok'))
        return 'good';

    return hosts.some(h => h.state !== null && h.state !== 'ok') ? 'bad' : 'muted';
}

// The reasons the product's host configuration is refused for, per platform, from its Hosts answer: the server gives the
// same text as the detail of what it does not send because of it.
function refusedReasons(hosts: ProductHosts | null): string[] {
    return (hosts?.platforms ?? []).filter(p => p.state === 'refused' && !!p.reason).map(p => p.reason!);
}

// A state as coloured text, as the prototype draws it; the detail in its title.
function stateText(state: string | null | undefined, detail: string | null | undefined, refused: readonly string[]): HTMLElement {
    const node = el('span', { className: `pl-state pl-state-${state ?? 'muted'} ${ToneClasses[stateTone(state, detail, refused)]}`,
        text: StateNames[state ?? ''] ?? state ?? '' });

    if (detail)
        node.title = detail;

    return node;
}

// The state of a source row: the word, its detail in the title; what a person must act on also under it.
function sourceStateCell(state: SourceState, refused: readonly string[]): HTMLElement {
    return el('td', {}, stateText(state.state, state.detail, refused),
        state.detail && (state.state === 'problem' || state.state === 'notAllowed')
            ? el('div', { className: 'pl-muted pl-small text-break', text: state.detail }) : null);
}

// The count of hosts not ok, as the tree shows it: red when one of them reports a problem (or the state is one), else muted.
function countTone(state: string | null | undefined, detail: string | null | undefined, hosts: readonly { state: string | null }[], refused: readonly string[]): Tone {
    return hostsTone(hosts) === 'bad' || stateTone(state, detail, refused) === 'bad' ? 'bad' : 'muted';
}

// The one state of a source on the tree, as a category's: "ok" when every host reads it, the count of hosts that report a
// problem, else the state in a word.
function sourceStateOnTree(state: SourceState, refused: readonly string[]): HTMLElement {
    const notOk = state.hosts.filter(h => h.state !== 'ok').length;
    const attrs = { 'data-pl-kind-state': state.state, title: state.detail ?? '' };

    if (state.state === 'read')
        return el('span', { className: `pl-state pl-state-ok ${ToneClasses.good}`, text: 'ok', attrs });

    if (notOk > 0)
        return el('span', { className: `pl-state pl-state-count ${ToneClasses[countTone(state.state, state.detail, state.hosts, refused)]}`, text: String(notOk), attrs });

    return el('span', { className: `pl-state pl-state-${state.state} ${ToneClasses[stateTone(state.state, state.detail, refused)]}`,
        text: (StateNames[state.state] ?? state.state).toLowerCase(), attrs });
}

// The quiet mark of a category a product without a type reads through a source of its own (journal units, containers, a
// folder). A type's sources outside its modules are not on the tree: they are under "Advanced settings" (#2118, mockup v3).
function ownMarker(): HTMLElement {
    return el('span', { className: 'pl-app-marker', text: 'on this product',
        attrs: { title: 'A category of this product: it has no product type, so it owns what it reads. Make a type from it to share them.' } });
}

// A read-only value of a category's card, as the prototype's two-column form draws it: monospace for a name or a path.
function readOnlyField(label: string, value: Node | string, monospace = true): HTMLElement {
    return el('div', { className: 'col-md-6' },
        el('div', { className: 'pl-label', text: label }),
        el('div', { className: `text-break pl-readonly${monospace ? ' font-monospace' : ''}`, attrs: { 'aria-readonly': 'true' } }, value));
}

function fillSelect(select: HTMLSelectElement, items: { value: string; text: string }[], selected: string | null, placeholder?: string): void {
    clear(select);

    if (placeholder !== undefined)
        select.appendChild(el('option', { text: placeholder, attrs: { value: '' } }));

    for (const item of items)
        select.appendChild(el('option', { text: item.text, attrs: { value: item.value } }));

    select.value = selected ?? '';
}

function plural(count: number, word: string): string {
    return `${count} ${word}${count === 1 ? '' : 's'}`;
}

// === Placeholders of the first version (#2118): drawn disabled, they do nothing ===

function openLogsPlaceholder(): HTMLButtonElement {
    return notYetButton('Open logs', "Will open this product's lines in the log viewer.", 'btn btn-sm btn-outline-secondary', 'fa-solid fa-arrow-up-right-from-square');
}

const ReportedRowComesBack = 'If the module reports its folder again, the row comes back.';

const TypeKindWins = 'A kind of the product type with the same module and kind name wins over the one the application declares.';

const OverriddenByType = "overridden by the type's kind";

// "Overridden by the type's kind": a declared kind the type's tree has a kind of the same name for, in the same module.
function overriddenMark(text: string = OverriddenByType): HTMLElement {
    return el('span', { className: `pl-declared-overridden ${ToneClasses.muted}`, text,
        attrs: { title: `${TypeKindWins} The type's kind is read instead (its mask and parsing).` } });
}

const SwitchedOffOnType = 'switched off on the type';

// "Switched off": a declared kind the type switched off (#2118 part 5e), read on no product of the type.
function switchedOffMark(text: string = SwitchedOffOnType): HTMLElement {
    return el('span', { className: `pl-declared-switched-off ${ToneClasses.muted}`, text,
        attrs: { title: 'The product type switched this kind off: it is read on no product of the type. Switch it on on "Logs of a type".' } });
}

// Whether a category of a type reads the module's containers rather than files (#2118, server 3.46.18).
function readsContainer(kind: TypeKind): boolean {
    return kind.readsFrom === 'container';
}

// What a category of the type's tree reads, as a quiet mark beside its name (mockup v3): "· files" or "· container".
function readsMark(kind: TypeKind): HTMLElement {
    return el('span', { className: 'pl-reads-mark', text: `\u00b7 ${readsContainer(kind) ? 'container' : 'files'}`,
        attrs: { 'data-pl-reads': readsContainer(kind) ? 'container' : 'files', 'aria-hidden': 'true' } });
}

// A module's default container as a tree write sends it (#2118, server 3.46.20): only beside a container category (left
// out otherwise, and the server drops it with the category); {} when its name is cleared, which removes it.
function defaultOfWrite(module: TypeModule): { defaultContainer?: { name?: string; prefix?: boolean } } {
    if (!module.kinds.some(readsContainer))
        return {};

    const name = module.defaultContainer?.name;

    return { defaultContainer: name ? { name, prefix: !!module.defaultContainer?.prefix } : {} };
}

// The reported rows of a module that are read (ProductLogsService.IsSetAsideForHosts): a refused one is read by nobody,
// and one for every host is set aside while the module reports from named hosts. With a folder entered for the module,
// those whose declared kinds are read in it.
function readReported(rows: ModuleLog[]): ModuleLog[] {
    const taken = rows.filter(r => r.state !== 'refused');

    return taken.some(r => !!r.host) ? taken.filter(r => !!r.host) : taken;
}

// The state of a kind declared with a reported row: on that row, or on the administrator's row of the module when a folder
// is entered for it (each host reads the kinds declared from it there).
function declaredKindState(report: ModuleLog, entered: ModuleLog | null | undefined, kind: string): ModuleKindState | undefined {
    return (entered ?? report).kinds.find(k => k.origin === 'application' && k.kind === kind
        && (!entered || (k.readOnHost ?? null) === (report.host ?? null)));
}

// One state of a kind read through several rows or hosts: the worst speaks for it (its detail names the host), with every
// host's report; a place no host reports for counts as one that is not ok.
function worstState(states: ModuleKindState[]): ModuleKindState | undefined {
    if (states.length < 2)
        return states[0];

    const reported = states.some(s => s.hosts.length > 0);

    return {
        ...states.reduce((a, b) => stateRank(b.state) < stateRank(a.state) ? b : a),
        hosts: states.flatMap(s => s.hosts.length > 0 || !reported ? s.hosts : [{ host: s.readOnHost ?? '', state: null, detail: s.detail ?? null }]),
    };
}

// The state of a type's kind on a row: where named hosts read an entered folder it is one per host.
function typeKindState(row: ModuleLog | null, kind: string): ModuleKindState | undefined {
    return worstState((row?.kinds ?? []).filter(s => s.origin !== 'application' && s.kind === kind));
}

// A few hosts by name, then how many more.
function listHosts(hosts: string[]): string {
    const shown = hosts.length > MaxHostsNamed + 1 ? hosts.slice(0, MaxHostsNamed) : hosts;

    return shown.join(', ') + (shown.length < hosts.length ? ` and ${hosts.length - shown.length} more` : '');
}

const MaxHostsNamed = 5;

// Who reads a folder entered on a product (`hosts`: null for every host).
function readOnText(hosts: string[] | null): string {
    return hosts ? `Read on ${listHosts(hosts)}, which ${hosts.length === 1 ? 'reports' : 'report'} this module` : 'Applies to every host of the product';
}

// A declared kind's start pattern and VRL, read-only behind an expander; null when it has neither.
function declaredParsing(kind: DeclaredKind): HTMLElement | null {
    if (!kind.startPattern && !kind.vrl)
        return null;

    return el('details', { className: 'pl-declared-parsing' }, el('summary', { className: 'pl-muted pl-small', text: 'Parsing' }),
        kind.startPattern ? el('div', {}, 'Start pattern: ', el('code', { text: kind.startPattern })) : null,
        kind.vrl ? el('div', {}, 'VRL:', el('pre', { className: 'mb-1 pl-declared-vrl', text: kind.vrl })) : null);
}

// "lines today" in the title of a category's card: shown as a dash, never a number.
function countersPlaceholder(): HTMLElement {
    return notYet('span', 'Will count the lines of this category read today.', 'small text-nowrap pl-not-yet-counters',
        '\u2014 lines today ', notYetMark());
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
    const switchOn = button('Switch on', 'btn btn-link btn-sm p-0 pl-small-link', onSwitchOn, SwitchOnTitle);
    switchOn.setAttribute('data-pl-switch-on', '');

    return switchOn;
}

function applicationKindActions(overridden: boolean, switchedOff: boolean, onOverride: () => void, onSwitch: () => void): HTMLElement {
    if (switchedOff)
        return el('div', { className: 'd-flex flex-wrap gap-3 pl-kind-actions' }, switchOnButton(onSwitch));

    const override = button('Override', 'btn btn-link btn-sm p-0 pl-small-link', onOverride, overridden ? AlreadyOverridden : OverrideTitle);
    override.setAttribute('data-pl-override', '');
    override.disabled = overridden;

    const switchOff = button('Switch off', 'btn btn-link btn-sm p-0 pl-small-link', onSwitch, overridden ? SwitchOffChangesNothing : SwitchOffTitle);
    switchOff.setAttribute('data-pl-switch-off', '');
    switchOff.disabled = overridden;

    return el('div', { className: 'd-flex flex-wrap gap-3 pl-kind-actions' }, override, switchOff);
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
    // Its state on each row of the product chosen in "State of" that reads it (null: none chosen).
    states: ModuleKindState[] | null;
}

function hostsOk(state: { hosts: ModuleKindHost[] } | null | undefined): string {
    return state ? `${state.hosts.filter(h => h.state === 'ok').length}/${state.hosts.length} hosts ok` : '';
}

// The one state of a category on the tree (the prototype's): "ok" when every host reads it, the count of hosts that report
// a problem, or the row's state in a word; nothing while no product is chosen in "State of".
function kindStateOnTree(state: (Pick<ModuleKindState, 'state' | 'detail'> & { hosts: ModuleKindHost[] }) | null | undefined,
    refused: readonly string[]): HTMLElement | null {
    if (!state)
        return null;

    const notOk = state.hosts.filter(h => h.state !== null && h.state !== 'ok').length;
    const attrs = { 'data-pl-kind-state': state.state ?? '', title: [hostsOk(state), state.detail].filter(Boolean).join('. ') };

    if (state.state === 'read' && notOk === 0)
        return el('span', { className: `pl-state pl-state-ok ${ToneClasses.good}`, text: 'ok', attrs });

    if (notOk > 0)
        return el('span', { className: `pl-state pl-state-count ${ToneClasses[countTone(state.state, state.detail, state.hosts, refused)]}`, text: String(notOk), attrs });

    return el('span', { className: `pl-state pl-state-${state.state ?? 'muted'} ${ToneClasses[stateTone(state.state, state.detail, refused)]}`,
        text: (StateNames[state.state ?? ''] ?? state.state ?? '').toLowerCase(), attrs });
}

const MaxWhere = 5;

// The states from worst to best, as the server orders them (ModuleLogState): the worst of several rows wins.
const StateOrder = ['noKinds', 'notAllowed', 'problem', 'notSent', 'waiting', 'read'];

function stateRank(state: string | null | undefined): number {
    const rank = StateOrder.indexOf(state ?? '');

    return rank < 0 ? StateOrder.length : rank;
}

// The base of a parsing name Override makes ("<module>-<kind>"): a parsing name is at most 64 characters, and
// uniqueParsingName may add " <n>".
const MaxMadeParsingName = 56;

// A module of the tree: its folder icon, its name and its controls.
function moduleHeader(name: string, ...rest: (Node | null)[]): HTMLElement {
    return el('div', { className: 'pl-tree-module' },
        el('i', { className: 'fa-regular fa-folder', attrs: { 'aria-hidden': 'true' } }),
        el('span', { className: 'pl-tree-module-name', text: name }),
        ...rest);
}

// The last line of the tree (mockup v3): system logs (the journal, /var/log, Windows events) belong to the computer, not
// to a product type; they will be set there.
function computerLogsLine(): HTMLElement {
    const mark = notYetMark('set on the computer, later');
    mark.classList.add('ms-auto');

    const line = notYet('div', 'System logs (the journal, /var/log, Windows events) will be set on the computer, not on a product type.',
        'pl-tree-module fw-normal pl-not-yet-node', el('span', { text: 'Computer logs' }), mark);
    line.id = 'plKindComputerLogs';

    return line;
}

interface Tab {
    load: () => Promise<void>;
    isDirty: () => boolean;
}

export function initModuleLogs(data: PageData): ModuleLogsTabs {
    const product = initProductTab(data);
    const type = initTypeTab(data);

    // Leaving the page drops the drafts of both tabs: the browser asks first, whatever leads away.
    window.addEventListener('beforeunload', event => {
        if (product.isDirty() || type.isDirty())
            event.preventDefault();
    });

    return { loadProduct: product.load, loadType: type.load };
}


// === Logs of a product ===

// A module of "Where the logs are" (mockup v3, 2026-12-15): its root folder and its containers, as the product enters
// them, beside what the type reads there.
interface WhereRow {
    module: string;
    // A module of the type's tree with a category.
    inType: boolean;
    // The folders the module reported through its collector (#2118, part 4), one per host: shown, never written by Save.
    // Its name is then not typed here, as a type module's is not.
    reported: ModuleLog[];
    // Added on this page and not saved yet.
    added: boolean;
    fileKinds: TypeKind[];
    containerKind: TypeKind | null;
    // A folder is entered here (its input is drawn) rather than the module's own; Change and Reset switch it.
    folderEntered: boolean;
    // The root folder entered here ('' while none), and the state the server answered for it (dropped by an edit).
    folder: string;
    folderState?: ModuleLog;
    // The Root folder kind is drawn: a folder is entered or reported, the row is the product's own, or the type reads
    // files of the module.
    showFolder: boolean;
    // The product's own containers of the module; null: none, so the type's default is read where there is one.
    containers: ContainerEntry[] | null;
    def: ContainerEntry | null;
    containerState?: ProductModuleContainers;
    containersEdited: boolean;
    // Draws again what the type reads in the module's containers ("this container", "these containers") as they are typed.
    refreshReads?: () => void;
    // Draws the row's State again after an edit: "Not saved" until Save, never the old state beside the new value.
    refreshState?: () => void;
    // Says again who reads the folder entered here, as the module is typed.
    refreshReadOn?: () => void;
}

function initProductTab(data: PageData): Tab {
    const busy = oneAtATime(byId<HTMLFieldSetElement>('plModTab'));
    const select = byId<HTMLSelectElement>('plModProductSelect');
    const empty = byId('plModEmpty');
    const failure = byId('plModFailed');
    const pane = byId('plMod');
    const rowsBody = byId('plModRows');
    const summary = byId('plModSummary');
    const dirtyNote = byId('plModDirty');
    const typeBox = byId('plModTypeBox');
    const typeEdit = byId('plModTypeEdit');
    const typeChange = byId('plModTypeChange');
    const typeSelect = byId<HTMLSelectElement>('plModTypeSelect');
    const sourceBody = byId('plModSourceRows');
    const saveBox = byId('plModSaveBox');
    const ruleNote = byId('plModEffectiveRule');
    let productId: string | null = data.productId ?? null;
    let answer: ProductModuleLogs | null = null;
    let typeTree: TypeModule[] = [];
    let rows: WhereRow[] = [];
    // The rows the modules reported through their collectors (#2118, part 4), drawn in the rows of their modules.
    let reported: ModuleLog[] = [];
    // The product's effective sources but the module-folder ones, by module (null: not read); or why the read failed.
    let groups: SourceGroup[] | null = null;
    // Why the product's host configuration is refused, per platform (refusedReasons): colours a "Not sent" it causes.
    let refused: string[] = [];
    let sourcesFailure: string | null = null;
    // Why the product's type could not be read: the type's modules and categories are then unknown, not empty.
    let typeFailure: string | null = null;

    byId('plModOpenLogs').appendChild(openLogsPlaceholder());
    setText(ruleNote, EffectiveRule);

    // Save shows in the card's last row once something changed.
    function markDirty(dirty: boolean): void {
        show(dirtyNote, dirty);
        show(saveBox, dirty);
    }

    function isDirty(): boolean {
        return !dirtyNote.classList.contains('d-none');
    }

    // Removes a row a module reported (#2118) on the server, after asking: it is not part of the draft, and Save never
    // sends it. An unsaved table stays as it is, checked at its next Save against the revision this removal left.
    function removeReported(row: ModuleLog): void {
        const id = productId;

        if (!id || !answer)
            return;

        const where = row.host ? `from host ${row.host}` : 'for every host';

        // The folder entered for the hosts that report the module is read on every host once none of them has a report that
        // is read, under the general ids: those hosts then read its files as new ones.
        const readOn = answer.modules.find(m => m.origin !== 'collector' && m.module === row.module)?.readOnHosts;
        const last = !!readOn && !reported.some(r => r !== row && r.module === row.module && !!r.host && r.state !== 'refused') && typeReadsFiles(row.module)
            ? `\n\nNo other host reports a folder of this module that can be read: every host then reads the folder entered here, and ${listHosts(readOn)} ${readOn.length === 1 ? 'reads' : 'read'} the type's categories of it again from the start, so their lines are stored twice.`
            : '';

        if (!window.confirm(`Remove the folder ${row.folder} that module ${row.module} reported ${where}?\n\n${ReportedRowComesBack}${last}`))
            return;

        const body = { module: row.module, host: row.host, expectedRevision: answer.revision };
        const keepDraft = isDirty();

        void busy(async () => {
            const result = await post<ProductLogs>('RemoveReportedModuleFolder', { productId: id }, body);

            if (failed(result)) {
                reportFailure(pane, result, summary);
                return;
            }

            await open(id, keepDraft ? result.data.revision : undefined);
        });
    }

    function removeButton(onClick: () => void, title?: string): HTMLButtonElement {
        return button('Remove', 'btn btn-link btn-sm p-0 text-danger pl-small-link', onClick, title);
    }

    // Save writes the folder of a row that has one; a module added here with neither a folder nor a container is sent too,
    // so the server says what it lacks.
    function sendsFolder(row: WhereRow): boolean {
        return (row.folderEntered && row.folder !== '') || (row.added && row.containers === null);
    }

    function showsContainers(row: WhereRow): boolean {
        return row.containerKind !== null || row.containers !== null || !!row.containerState;
    }

    // One row per module: the type's modules in the tree's order, then the product's own modules, then those only reported.
    function buildRows(modules: ModuleLog[], containers: ModuleContainer[], containerModules: ProductModuleContainers[]): WhereRow[] {
        const built: WhereRow[] = [];
        const find = (module: string) => built.find(r => r.module === module);
        const add = (module: string, inType: boolean): WhereRow => {
            const row: WhereRow = { module, inType, reported: [], added: false, fileKinds: [], containerKind: null, folderEntered: false, folder: '',
                showFolder: !inType, containers: null, def: null, containersEdited: false };
            built.push(row);
            return row;
        };

        for (const module of typeTree) {
            if (module.kinds.length === 0)
                continue;

            const row = add(module.name, true);
            row.fileKinds = module.kinds.filter(k => !readsContainer(k));
            row.containerKind = module.kinds.find(readsContainer) ?? null;
            row.showFolder = row.fileKinds.length > 0;
        }

        for (const module of modules.filter(m => m.origin !== 'collector')) {
            const row = find(module.module) ?? add(module.module, false);
            row.folderEntered = true;
            row.folder = module.folder;
            row.folderState = module;
            row.showFolder = true;
        }

        for (const container of containers) {
            const row = find(container.module) ?? add(container.module, false);
            row.containers = [...row.containers ?? [], { name: container.name, prefix: !!container.prefix }];
        }

        for (const state of containerModules) {
            const row = find(state.module) ?? add(state.module, false);
            row.containerState = state;
            row.def = entryOf(state.default);
        }

        // A product's own module with containers and no folder shows its containers only.
        for (const row of built)
            if (!row.inType && !row.folderState && row.containers !== null)
                row.showFolder = false;

        return placeReported(built).filter(r => r.showFolder || showsContainers(r));
    }

    // Puts the reported folders in the rows of their modules; a module only its collector names gets a row of its own,
    // and loses it with its last reported folder unless something was entered for it. Called again when a removal
    // re-reads the reports beside an unsaved table, so the draft keeps its rows.
    function placeReported(table: WhereRow[]): WhereRow[] {
        for (const row of table)
            row.reported = row.added ? [] : reported.filter(r => r.module === row.module);

        const kept = table.filter(r => r.inType || r.added || r.reported.length > 0 || r.folderEntered || !!r.folderState || showsContainers(r));

        for (const report of reported) {
            let row = kept.find(r => !r.added && r.module === report.module);

            if (!row) {
                row = { module: report.module, inType: false, reported: reported.filter(r => r.module === report.module), added: false, fileKinds: [],
                    containerKind: null, folderEntered: false, folder: '', showFolder: true, containers: null, def: null, containersEdited: false };
                kept.push(row);
            }

            row.showFolder = true;
        }

        return kept;
    }

    // Each kind's state, from the server: the folder's row state, the containers' module state. "Not saved" after an edit,
    // drawn again as it is made (refreshState).
    function stateCell(row: WhereRow): HTMLElement {
        const td = el('td');
        row.refreshState = () => fillState(td, row);
        row.refreshState();

        return td;
    }

    function fillState(td: HTMLElement, row: WhereRow): void {
        clear(td);
        const parts: [string, Node][] = [];

        if (row.showFolder) {
            if (row.folderEntered && row.folderState && row.folder === row.folderState.folder)
                parts.push(['Root folder', stateWithDetail(row.folderState.state, row.folderState.detail)]);
            else if (row.folder || row.folderState)
                parts.push(['Root folder', el('span', { className: 'text-body-secondary', text: 'Not saved' })]);
            // Nothing entered: each host reads the folder the module reported from it.
            else if (row.reported.length > 0)
                for (const report of row.reported)
                    parts.push([row.reported.length > 1 ? `Root folder, ${hostOf(report)}` : 'Root folder', stateWithDetail(report.state, report.detail)]);
            else if (row.fileKinds.length > 0)
                parts.push(['Root folder', el('span', { className: 'text-body-secondary', text: 'No root folder: its file categories are not read' })]);
        }

        if (showsContainers(row)) {
            if (row.containersEdited)
                parts.push(['Containers', el('span', { className: 'text-body-secondary', text: 'Not saved' })]);
            else if (row.containerState)
                parts.push(['Containers', stateWithDetail(row.containerState.state, row.containerState.detail)]);
        }

        for (const [label, node] of parts)
            td.appendChild(el('div', { className: 'pl-where-state', attrs: { 'data-pl-state-of': label === 'Containers' ? 'containers' : 'folder' } },
                parts.length > 1 ? el('span', { className: 'pl-muted pl-small', text: `${label}: ` }) : null, node));

        if (parts.length === 0)
            td.appendChild(el('span', { className: 'text-body-secondary', text: 'Not saved' }));
    }

    function stateWithDetail(state: string, detail: string | null): HTMLElement {
        return el('span', {}, stateText(state, detail, refused),
            detail ? el('div', { className: 'small text-body-secondary text-break', text: detail }) : null);
    }

    // A category's own state, where the State cell does not say it: nothing when it is the row's, so the row stays short. The
    // cell gives the reason of one category only, so another that a person must act on, or that is not sent, for a reason of
    // its own says it. A reason that differs by the category's name alone is the cell's, except past the cap: there the name
    // is what it says.
    function ownState(place: ModuleLog | null, kind: ModuleKindState | undefined): HTMLElement | null {
        if (!place || !kind?.state)
            return null;

        // A type's category one of several hosts waits for says which, as the line itself names no host.
        const tellsWhy = ['notAllowed', 'problem', 'notSent'].includes(kind.state) || (kind.state === 'waiting' && kind.origin !== 'application' && !!kind.readOnHost);
        const reason = (k: ModuleKindState | undefined) =>
            kind.state === 'notSent' ? k?.detail ?? null : k?.detail?.replace(`${k.kind}: `, '') ?? null;
        const named = place.kinds.find(k => k.detail === place.detail);

        if (kind.state === place.state && (!tellsWhy || reason(kind) === reason(named)))
            return null;

        return el('span', { className: 'pl-own-state', attrs: { 'data-pl-own-state': kind.state } }, ' \u00b7 ', stateText(kind.state, kind.detail, refused),
            tellsWhy && kind.detail ? el('span', { className: 'pl-muted pl-small text-break', text: ` ${kind.detail}` }) : null);
    }

    // What is read in a root folder: the type's file categories, then every category the module declared with `reports`, also
    // those not read, with the reason. `place`: the row that says their states (the reported row, or the administrator's whose
    // folder is entered); null while the folder is edited and not saved, so no state is known.
    function fileReads(row: WhereRow, folder: string, place: ModuleLog | null, reports: ModuleLog[]): HTMLElement {
        const path = (mask: string) => folder
            ? pathNode(folder, mask)
            : el('span', { className: 'pl-path pl-muted', text: `<root folder>/${mask}` });
        const line = (mask: string, state: ModuleKindState | undefined, ...rest: (Node | null)[]) =>
            el('span', place && state?.detail ? { attrs: { title: state.detail } } : {}, path(mask), ...rest);
        const read = readReported(row.reported);

        const ofType: [string, Node | string][] = typeFailure
            ? [['\u2014', 'The product type could not be read: what it reads here is not known.']]
            : row.fileKinds.map(k => {
                const state = typeKindState(place, k.name);

                return [k.name, line(k.mask ?? '', state, ownState(place, state))];
            });

        const declared = reports.flatMap(report => (report.declaredKinds ?? []).map((kind): [string, Node] => {
            // In an entered folder the State cell is that folder's: a report that is not read says so here.
            const reportNotRead = row.folderEntered && !read.includes(report)
                ? el('span', { className: `pl-declared-not-read ${ToneClasses.muted}`, attrs: report.detail ? { title: report.detail } : {},
                    text: report.state === 'refused' ? 'not read: its report is refused' : 'not read: the module reports per host' })
                : null;
            const notRead = kind.overriddenByType ? overriddenMark() : kind.switchedOffByType ? switchedOffMark() : reportNotRead;
            const state = notRead || !place ? undefined : declaredKindState(report, row.folderEntered ? place : null, kind.name);
            const own = ownState(place, state);
            // Not sent: the line says so, with the reason when it is one of its own.
            const notSent = state?.state === 'notSent';
            const where = !row.folderEntered ? '' : notRead || (own && notSent) ? ` (${hostOf(report)})`
                : notSent ? `, not sent to ${hostOf(report)}` : report.host ? `, read on ${report.host} only` : '';
            const value = line(kind.mask, state, el('span', { className: 'pl-muted pl-small', text: ` declared by the application${where}${notRead ? ', ' : ''}` }),
                notRead, own, declaredParsing(kind));
            value.setAttribute('data-pl-declared-kind', kind.name);
            value.setAttribute('data-pl-declared-from', report.host ?? '');

            return [kind.name, value];
        }));

        if (ofType.length + declared.length > 0)
            return readsList([...ofType, ...declared]);

        return readsList([['\u2014', !answer?.productType
            ? 'Without a product type no module has categories: nothing is read.'
            : `The type has no file category for ${row.module || 'this module'}`]]);
    }

    function hostOf(report: ModuleLog): string {
        return report.host ?? 'every host';
    }

    // The folders the module reported, one per host, read-only (a report changes with the module's next one). Remove is for
    // a host that is gone or renamed: it takes the report away on the server at once.
    function reportedFolders(row: WhereRow, withReads: boolean): HTMLElement[] {
        return row.reported.map(report => el('div', { className: 'pl-reported-folder', attrs: { 'data-pl-reported-host': report.host ?? '' } },
            el('div', { className: 'pl-reported-line' },
                el('span', { className: 'pl-reported-host text-break', text: hostOf(report) }),
                el('div', { className: 'pl-reported-path font-monospace text-break', text: report.folder, attrs: { 'aria-readonly': 'true' } }),
                removeButton(() => removeReported(report), `Remove this reported folder (a host that is gone or renamed). ${ReportedRowComesBack}`)),
            withReads ? fileReads(row, report.folder, row.folderState ? null : report, [report]) : null));
    }

    // The hosts that read the folder entered here, or null for every host: as the server answered for a saved row; for one
    // not saved yet, as it decides when the row is added (LogModuleFolder.OfReportingHosts).
    function hostsReading(row: WhereRow): string[] | null {
        if (row.folderState)
            return row.folderState.readOnHosts ?? null;

        const named = reported.filter(r => r.module === row.module && !!r.host);

        return named.some(r => r.state !== 'refused') ? named.map(r => r.host!) : null;
    }

    // Whether the type reads files of the module, as far as it is known.
    function typeReadsFiles(module: string): boolean {
        return typeFailure !== null || typeTree.some(m => m.name === module && m.kinds.some(k => !readsContainer(k)));
    }

    // Save takes entered folders away, whether by Reset, by the row's Remove or by an empty input. It asks when that makes
    // hosts read files again: a folder read on every host (entered before the module reported from named hosts) has the
    // general source ids, the folder reported from a host its own.
    function confirmRemovedFolders(written: string[]): boolean {
        const lines = (answer?.modules ?? [])
            .filter(m => m.origin !== 'collector' && !m.readOnHosts && !written.includes(m.module) && typeReadsFiles(m.module))
            .map(m => ({ module: m.module, hosts: reported.filter(r => r.module === m.module && !!r.host && r.state !== 'refused').map(r => r.host!) }))
            .filter(m => m.hosts.length > 0)
            .map(m => `The folder of module ${m.module} is read on every host now. Without it, each host that reported the module `
                + `(${listHosts(m.hosts)}) reads the type's categories of this module again from the start, so their lines are stored twice.`);

        return lines.length === 0 || window.confirm(`Remove the folder entered here?\n\n${lines.join('\n\n')}`);
    }

    function focusInFolder(row: WhereRow, what: string): void {
        rowsBody.querySelector<HTMLElement>(`tr[data-pl-module-row="${CSS.escape(row.module)}"] [data-pl-root-folder] ${what}`)?.focus();
    }

    // Change: a folder entered here, from the one the module reported (the first that is read, if any is).
    function changeFolder(row: WhereRow): void {
        row.folderEntered = true;
        row.folder = readReported(row.reported)[0]?.folder ?? '';

        // An input opened empty changes nothing until a folder is typed.
        if (row.folder || row.folderState)
            markDirty(true);

        render();
        focusInFolder(row, 'input');
    }

    // Reset: the module's own folder again. Save then removes the folder entered here; the reported ones were never gone.
    function resetFolder(row: WhereRow): void {
        if (row.folder || row.folderState)
            markDirty(true);

        row.folderEntered = false;
        row.folder = '';
        render();
        focusInFolder(row, 'button[data-pl-change-folder]');
    }

    // The root folder of a module (owner, 2026-12-15): the module sets it itself, through its collector, and an
    // administrator may enter another with Change. Three states: reported, entered here, neither.
    // index: the row's place in the folders Save writes; null when Save does not write its folder (no key, so the error of
    // another row's folder never lands here).
    function folderKind(row: WhereRow, index: number | null): HTMLElement {
        if (!row.folderEntered) {
            const isReported = row.reported.length > 0;
            const change = button('Change', 'btn btn-link btn-sm p-0 pl-small-link', () => changeFolder(row),
                isReported ? `Enter another folder here, read instead of the reported one. ${readOnText(hostsReading(row))}.`
                    : 'Enter the folder here: it is read on every host of the product.');
            change.setAttribute('data-pl-change-folder', '');

            return isReported
                ? kindBlock({ 'data-pl-root-folder': 'reported' }, 'Root folder', [reportedMark(), change], false, ...reportedFolders(row, true))
                : kindBlock({ 'data-pl-root-folder': 'none' }, 'Root folder',
                    [el('span', { className: 'pl-muted pl-small', text: 'The module has not reported its folder yet' }), change], false, fileReads(row, '', null, []));
        }

        const input = el('input', { className: 'form-control form-control-sm font-monospace pl-row-input',
            attrs: { placeholder: '/var/log/app/api or D:\\Logs\\Api', ...(index !== null ? { 'data-error-key': `modules[${index}].folder` } : {}),
                autocomplete: 'off', spellcheck: 'false', 'aria-label': `Root folder of ${row.module || 'the module'}` } });
        input.value = row.folder;
        const mark = el('span');
        const reads = el('div');
        const readOn = el('span', { className: 'pl-muted pl-small', attrs: { 'data-pl-read-on': '' } });
        row.refreshReadOn = () => {
            const hosts = hostsReading(row);
            setText(readOn, readOnText(hosts));
            readOn.title = hosts?.join(', ') ?? '';
        };
        row.refreshReadOn();
        const refresh = () => {
            clear(mark);
            mark.appendChild(row.folder ? hereMark() : el('span', { className: 'pl-muted pl-small', text: 'none entered' }));
            clear(reads);
            reads.appendChild(fileReads(row, row.folder, row.folderState?.folder === row.folder ? row.folderState : null, row.reported));
        };
        refresh();

        input.addEventListener('input', () => {
            row.folder = input.value.trim();
            markDirty(true);
            refresh();
            row.refreshState?.();
        });

        // A module typed here that has nothing but its folder: the row's Remove takes it away.
        const reset = row.inType || row.reported.length > 0 || row.containers !== null
            ? button('Reset', 'btn btn-link btn-sm p-0 pl-small-link', () => resetFolder(row), row.reported.length > 0
                ? 'Removes the folder entered here: each host reads the folder the module reported again, after Save.'
                : 'Removes the folder entered here, after Save.')
            : null;
        reset?.setAttribute('data-pl-reset-folder', '');

        return kindBlock({ 'data-pl-root-folder': 'product' }, 'Root folder',
            [mark, reset, readOn], false, input, reads,
            row.reported.length > 0 ? el('div', { className: 'pl-reported-unused', attrs: { 'data-pl-reported-unused': '' } },
                el('div', { className: 'pl-muted pl-small', text: 'Folders reported by the module, not read while one is entered here:' }),
                ...reportedFolders(row, false)) : null);
    }

    function entryRow(row: WhereRow, entry: ContainerEntry, editable: boolean, key: string | null, onRemove?: () => void): HTMLElement {
        const input = el('input', { className: 'form-control form-control-sm font-monospace pl-row-input',
            attrs: { 'aria-label': `Container of ${row.module || 'the module'}`, autocomplete: 'off', spellcheck: 'false', placeholder: 'container-name',
                ...(key ? { 'data-error-key': `${key}.name` } : {}) } });
        input.value = entry.name;
        input.readOnly = !editable;

        const match = matchSelect(entry.prefix, 'How the name matches', editable ? prefix => { entry.prefix = prefix; containersChanged(row); } : undefined);

        if (key)
            match.setAttribute('data-error-key', `${key}.prefix`);

        if (editable)
            input.addEventListener('input', () => { entry.name = input.value.trim(); containersChanged(row); });

        const remove = onRemove ? button('', 'btn btn-link btn-sm p-0 text-body-secondary pl-small-link', onRemove, 'Remove this container') : null;

        if (remove) {
            remove.appendChild(el('i', { className: 'fa-solid fa-xmark', attrs: { 'aria-hidden': 'true' } }));
            remove.setAttribute('aria-label', 'Remove this container');
        }

        return el('div', { className: 'pl-container-entry', attrs: { 'data-pl-container-entry': entry.name } }, input, match, remove ?? el('span'));
    }

    function containersChanged(row: WhereRow): void {
        row.containersEdited = true;
        markDirty(true);
        row.refreshReads?.();
        row.refreshState?.();
    }

    function setContainers(row: WhereRow, containers: ContainerEntry[] | null): void {
        row.containers = containers && containers.length > 0 ? containers : null;
        containersChanged(row);
        render();
    }

    function containersKind(row: WhereRow): HTMLElement {
        const own = row.containers;
        const typeName = answer?.productType ?? null;
        const marks: (Node | null)[] = [];
        const body: (Node | null)[] = [];

        if (own) {
            marks.push(hereMark('Entered here', "This product's own containers: they replace the type's default, never add to it."));

            if (row.def) {
                const reset = button(`Reset to default (${row.def.name})`, 'btn btn-link btn-sm p-0 pl-small-link', () => setContainers(row, null),
                    "Removes this module's own containers: its hosts read the type's default again, after Save.");
                reset.setAttribute('data-pl-reset-default', '');
                marks.push(reset);
            }

            own.forEach((entry, j) => body.push(entryRow(row, entry, true, `containers[${containerIndex(row) + j}]`,
                () => setContainers(row, own.filter((_, i) => i !== j)))));
        }
        else if (row.def) {
            const def = row.def;
            const change = button('Change', 'btn btn-link btn-sm p-0 pl-small-link', () => {
                setContainers(row, [{ ...def }]);
                rowsBody.querySelector<HTMLInputElement>(`tr[data-pl-module-row="${CSS.escape(row.module)}"] [data-pl-containers] input`)?.focus();
            }, "Copies the type's default into an entry of this product, to edit.");
            change.setAttribute('data-pl-change-default', '');
            marks.push(defaultMark(typeName), change);
            body.push(entryRow(row, def, false, null));
        }
        else
            marks.push(el('span', { className: 'pl-muted pl-small', text: 'none listed' }));

        if (own || !row.def) {
            const more = button('+ container', 'btn btn-link btn-sm p-0 pl-small-link', () => setContainers(row, [...own ?? [], { name: '', prefix: false }]),
                'Add a container this module runs as');
            more.setAttribute('data-pl-add-container', '');
            body.push(el('div', {}, more));
        }

        const reads = el('div');
        row.refreshReads = () => {
            const read = row.containers ?? (row.def ? [row.def] : []);
            clear(reads);
            reads.appendChild(typeFailure
                ? readsList([['\u2014', 'The product type could not be read: what it reads here is not known.']])
                : !row.containerKind
                    ? readsList([['\u2014', `The type has no container category for ${row.module || 'this module'}`]])
                    : read.length === 0
                        ? readsList([[row.containerKind.name, 'reads nothing: no containers listed and no default']])
                        : readsList([[row.containerKind.name, read.length > 1 || read.some(e => e.prefix) ? 'reads these containers' : 'reads this container']]));
        };
        row.refreshReads();
        body.push(reads);

        return kindBlock({ 'data-pl-containers': own ? 'product' : row.def ? 'type' : 'none' }, 'Containers', marks, !own && !!row.def, ...body);
    }

    // The index in the written list of a row's first own container: the rows before it, in order.
    function containerIndex(row: WhereRow): number {
        let index = 0;

        for (const other of rows) {
            if (other === row)
                break;

            index += other.containers?.length ?? 0;
        }

        return index;
    }

    function render(): void {
        clear(rowsBody);

        // The product's default module is always there (the sources render it); a note only when nothing could be read.
        if (rows.length === 0 && !answer)
            rowsBody.appendChild(noteRow('No module folder yet.', 4));

        let sent = 0;

        rows.forEach((row, index) => {
            // The error keys follow the records Save writes: a row's folder is modules[i] only when it is written, and the
            // module of a row that writes containers only is that of its first container (containers[j].module).
            const folderIndex = sendsFolder(row) ? sent++ : null;
            const moduleKey = folderIndex !== null ? `modules[${folderIndex}].module`
                : row.containers?.length ? `containers[${containerIndex(row)}].module` : null;
            let moduleCell: HTMLElement;

            // Its name is the type's or its collector's: not typed here.
            const named = row.inType || row.reported.length > 0;

            if (named)
                moduleCell = el('td', { className: 'pl-where-module' }, row.module);
            else {
                const module = el('input', { className: 'form-control form-control-sm pl-row-input',
                    attrs: { placeholder: 'Api', 'aria-label': 'Module', ...(moduleKey ? { 'data-error-key': moduleKey } : {}), autocomplete: 'off' } });
                module.value = row.module;
                module.addEventListener('input', () => {
                    row.module = module.value.trim();
                    row.folderState = undefined;
                    row.refreshReadOn?.();
                    markDirty(true);
                });
                moduleCell = el('td', {}, module);
            }

            const where = el('td', { className: 'pl-where-cell' },
                row.showFolder ? folderKind(row, folderIndex) : null,
                showsContainers(row) ? containersKind(row) : null);

            // A module of the product only: it may get containers too.
            if (!row.inType && !showsContainers(row)) {
                const more = button('+ container', 'btn btn-link btn-sm p-0 pl-small-link', () => setContainers(row, [{ name: '', prefix: false }]),
                    'Add a container this module runs as');
                more.setAttribute('data-pl-add-container', '');
                where.appendChild(more);
            }

            const removable = !named || row.folder !== '' || row.containers !== null;

            rowsBody.appendChild(el('tr', { attrs: { 'data-pl-module-row': row.module, ...(row.reported.length > 0 ? { 'data-pl-reported': '' } : {}) } },
                moduleCell,
                where,
                stateCell(row),
                el('td', { className: 'text-end' }, removable ? removeButton(() => {
                    if (named) {
                        row.folderEntered = false;
                        row.folder = '';
                        row.containersEdited = row.containersEdited || row.containers !== null;
                        row.containers = null;
                    }
                    else
                        rows.splice(index, 1);

                    markDirty(true);
                    render();
                }, named ? "Removes what this product entered for the module: its root folder and its own containers." : undefined) : null)));
        });

        // Only over a table that was read: after a failed read nothing is known about the reported rows.
        show(byId('plModNoneReported'), !!answer && reported.length === 0);
        show(ruleNote, rows.some(showsContainers));
        renderSources();
    }

    // The conventional folder is a module folder too (the prototype's): one row under the product's default module, named
    // after the product. The containers convention is a row too, but only when it reads something: the Linux agent reads
    // no container it is not given by name, so without names it reads nothing and is shown nowhere (mockup v3). What else
    // the product reads is a category of its type, or of the product when it has none, on "Logs of a type".
    function renderSources(): void {
        clear(sourceBody);

        if (!answer)
            return;

        if (sourcesFailure !== null) {
            sourceBody.appendChild(noteRow(`The product's sources could not be read: ${sourcesFailure}`, 4));
            return;
        }

        const conventions = (groups ?? []).flatMap(g => g.rows)
            .filter(r => r.id === 'convention:root' || (r.id === 'convention:containers' && readsContainers(r.source)));

        for (const row of conventions)
            sourceBody.appendChild(el('tr', { attrs: { 'data-pl-source': row.id, 'data-pl-source-module': answer.productName } },
                el('td', { className: 'pl-source-module', text: answer.productName, attrs: { title: DefaultModuleTitle } }),
                el('td', { className: 'pl-source-cell' }, el('span', { className: 'pl-source-kind', text: row.kind }), ' ', readsNode(row.source), ' ',
                    defaultMark(null, setByText(row)), el('span', { className: 'visually-hidden', text: setByTitle(row, answer!.productType) })),
                sourceStateCell(row.state, refused),
                el('td')));
    }

    // The containers convention reads something only when it is on and names containers (HostConfigurationComposer).
    function readsContainers(source: LogSource): boolean {
        const names = source['includeNames'];

        return source.enabled !== false && Array.isArray(names) && names.length > 0;
    }

    function renderType(type: string | null): void {
        const badge = byId('plModTypeBadge');
        setText(byId('plModProductType'), type ?? 'none');
        badge.title = type ? 'The product type says which modules and categories are read, and how they are parsed.'
            : 'Without a product type no module has categories: nothing is read.';
        badge.classList.toggle('text-bg-warning', !type);
        show(typeEdit, false);
        show(typeChange, true);
    }

    // No product, or one that could not be read: nothing of the one before stays on the page, nor its draft, unless it waits
    // for the Retry of its own product.
    function showNothing(keepDraft = false): void {
        show(pane, false);
        show(typeBox, false);
        answer = null;

        if (!keepDraft) {
            rows = [];
            markDirty(false);
        }
    }

    // keepDraftAt: keep the unsaved administrator's rows, to be saved against this revision (after a reported row's removal).
    async function open(id: string | null, keepDraftAt?: number): Promise<void> {
        productId = id;
        show(summary, false);
        show(failure, false);
        show(empty, !id);

        const advanced = byId<HTMLAnchorElement>('plModAdvanced');
        show(advanced, !!id);

        if (!id) {
            showNothing();
            return;
        }

        advanced.href = `/ProductLogs?tab=products&product=${encodeURIComponent(id)}`;

        // The hosts card and the product's sources (with their states from the same hosts answer) are read beside the table.
        const sourcesRead = Promise.all([loadShippingHosts(id), get<ProductLogs>('Product', { productId: id })]);
        const result = await get<ProductModuleLogs>('ProductModules', { productId: id });
        // The type's tree: which modules have file categories (and their masks) and a container category.
        const tree = !failed(result) && result.data.productType ? await get<ProductType>('ProductType', { name: result.data.productType }) : null;
        const [hosts, product] = await sourcesRead;

        if (failed(result)) {
            showNothing(keepDraftAt !== undefined);
            showRetry(failure, keepDraftAt === undefined ? `The product could not be read: ${result.message}`
                : `The reported folder is removed, but the product could not be read again: ${result.message} The unsaved changes are kept; Retry shows them.`,
                () => void busy(() => open(id, keepDraftAt)));
            return;
        }

        groups = failed(product) ? null : sourceGroups(product.data, hosts);
        refused = refusedReasons(hosts);
        sourcesFailure = failed(product) ? product.message : null;

        answer = result.data;
        show(pane, true);
        show(typeBox, true);
        typeTree = tree && !failed(tree) ? tree.data.modules ?? [] : [];
        // A type that cannot be read is said so: its modules and categories are unknown, not empty.
        typeFailure = tree && failed(tree) ? tree.message : null;
        setText(byId('plModProductName'), answer.productName);
        renderType(answer.productType);
        reported = answer.modules.filter(m => m.origin === 'collector');

        if (typeFailure)
            showSummary(summary, `The product type ${answer.productType} could not be read: ${typeFailure.replace(/\.?$/, '.')} What it reads in each module is not shown.`, []);

        if (keepDraftAt !== undefined) {
            answer.revision = keepDraftAt;
            rows = placeReported(rows);

            // What the saved folders are read on, and their states, follow the reports.
            for (const row of rows)
                if (row.folderState)
                    row.folderState = answer.modules.find(m => m.origin !== 'collector' && m.module === row.module) ?? row.folderState;

            render();
            return;
        }

        rows = buildRows(answer.modules, answer.containers ?? [], answer.containerModules ?? []);
        markDirty(false);
        render();
    }

    byId('plModAdd').addEventListener('click', () => {
        rows.push({ module: '', inType: false, reported: [], added: true, fileKinds: [], containerKind: null, folderEntered: true, folder: '', showFolder: true,
            containers: null, def: null, containersEdited: false });
        markDirty(true);
        render();
    });

    byId('plModSave').addEventListener('click', () => {
        // Drawn again first, so the fields' error keys follow the lists written.
        render();

        // As typed (the fields trim what is typed) or as stored: a value nobody edited is sent back unchanged.
        const modules = rows.filter(sendsFolder).map(r => ({ module: r.module, folder: r.folder }));

        if (!answer || !confirmRemovedFolders(modules.map(m => m.module)))
            return;

        const body = {
            modules,
            containers: rows.flatMap(r => (r.containers ?? []).map(c => ({ module: r.module, name: c.name, prefix: c.prefix }))),
            expectedRevision: answer.revision,
        };

        void busy(async () => {
            const result = await post<unknown>('SetProductModules', { productId: productId! }, body);

            if (failed(result)) {
                reportFailure(pane, result, summary);
                return;
            }

            await open(productId);
        });
    });

    // The product's type, as the Products tab sets it (SetProductType): the module table is read again after it.
    typeChange.addEventListener('click', () => {
        fillSelect(typeSelect, data.productTypes.map(t => ({ value: t, text: t })), answer?.productType ?? null, '(none)');
        clearErrors(typeEdit);
        show(typeChange, false);
        show(typeEdit, true);
        typeSelect.focus();
    });

    byId('plModTypeCancel').addEventListener('click', () => renderType(answer?.productType ?? null));

    byId('plModTypeSet').addEventListener('click', () => {
        const id = productId;

        if (!id || !answer)
            return;

        if (isDirty() && !window.confirm('Setting the type drops the unsaved changes of the table. Go on?'))
            return;

        void busy(async () => {
            const value = typeSelect.value || null;
            const result = await post<ProductLogs>('SetProductType', { productId: id }, { productType: value });

            if (failed(result)) {
                reportFailure(typeEdit, result, summary);
                return;
            }

            const item = data.products.find(p => p.productId === id);

            if (item)
                item.productType = result.data.productType;

            await open(id);
        });
    });

    fillSelect(select, data.products.map(p => ({ value: p.productId, text: p.productName })), productId, 'Choose a product');
    const openSelected = () => busy(() => open(select.value || null));
    select.addEventListener('change', () => void openSelected());

    // Reopening the tab keeps an unsaved table.
    return { isDirty, load: async () => isDirty() ? undefined : openSelected() };
}


// === Logs of a type ===

// The value of a product without a type in the type select (owner, 2026-12-13).
const ProductPrefix = 'product:';

function initTypeTab(data: PageData): Tab {
    const busy = oneAtATime(byId<HTMLFieldSetElement>('plKindTab'));
    const typeSelect = byId<HTMLSelectElement>('plKindTypeSelect');
    const layout = byId('plKindLayout');
    const noType = byId('plKindNoType');
    const failure = byId('plKindFailed');
    const tree = byId('plKindTree');
    const card = byId('plKindCard');
    const stateBox = byId('plKindStateBox');
    const stateOf = byId<HTMLSelectElement>('plKindStateOf');
    const typeBadge = byId('plKindTypeBadge');
    const modulesList = byId('plKindModules');
    const newModule = byId<HTMLInputElement>('plKindNewModule');
    const emptyNote = byId('plKindEmpty');
    const summary = byId('plKindSummary');
    const editor = byId('plKind');
    const declaredView = byId('plKindDeclared');
    const newModuleBox = byId('plKindNewModuleBox');
    const newModuleToggle = byId('plKindAddModuleToggle');
    const saveBar = byId('plKindSaveBar');
    const dirtyNote = byId('plKindDirty');
    const applied = byId('plKindApplied');
    const name = byId<HTMLInputElement>('plKindName');
    const mask = byId<HTMLInputElement>('plKindMask');
    const readsFrom = byId<HTMLSelectElement>('plKindReadsFrom');
    const filesBox = byId('plKindFilesBox');
    const filesOn = byId('plKindFilesOn');
    const containersBox = byId('plKindContainersBox');
    const containersNote = byId('plKindContainersNote');
    const containersOn = byId('plKindContainersOn');
    const defaultsBox = byId('plKindDefaults');
    const defaultName = byId<HTMLInputElement>('plKindDefaultName');
    const defaultMatch = byId<HTMLSelectElement>('plKindDefaultMatch');
    const defaultPrefilled = byId('plKindDefaultPrefilled');
    const parsingSelect = byId<HTMLSelectElement>('plKindParsing');
    const usedBy = byId('plKindUsedBy');
    const parsingFields = byId('plKindParsingFields');
    const parsingName = byId<HTMLInputElement>('plKindParsingName');
    const start = byId<HTMLInputElement>('plKindStart');
    const vrl = byId<HTMLTextAreaElement>('plKindVrl');
    const startNote = byId('plKindStartNote');
    const newTypeBox = byId('plKindNewTypeBox');
    const newTypeToggle = byId('plKindNewTypeToggle');
    const newTypeName = byId<HTMLInputElement>('plKindNewTypeName');
    const ownView = byId('plKindOwn');
    const productBox = byId('plKindProductBox');
    const makeTypeBox = byId('plKindMakeTypeBox');
    const makeTypeToggle = byId('plKindMakeTypeToggle');
    const makeTypeName = byId<HTMLInputElement>('plKindMakeTypeName');
    const moveNotice = byId('plKindMoveNotice');
    const outsideModules = byId('plKindOutsideModules');
    const addSource = byId('plKindAddSource');
    let type: ProductType | null = null;
    // A product without a type open on the tab (picked under "Products without a type"): it owns what it reads.
    let ownerProduct: ProductLogs | null = null;
    // The sources of a product without a type in the draft, but its convention entries. A type's sources outside its
    // modules (old data) are not edited here: they are under "Advanced settings" (mockup v3).
    let ownSources: LogSource[] = [];
    let selectedOwn: number | null = null;
    let dirty = false;
    // The product in "State of", read with its hosts: the states of the sources, and whether it has own sources to move.
    let stateProduct: ProductLogs | null = null;
    let stateHosts: ProductHosts | null = null;
    let modules: TypeModule[] = [];
    let parsings: Parsing[] = [];
    // The category open in the card: one set here (indexes into the draft), or one an application declares (by name).
    let selected: { module: number; kind: number } | null = null;
    let selectedDeclared: { module: string; kind: string } | null = null;
    // The module rows of the product in "State of", by module: an administrator's row, or the rows its collectors reported.
    let states: Map<string, ModuleLog[]> = new Map();
    // The module table of the product in "State of" (its folders, its containers with their states): the "On <product>"
    // lines of a category's card.
    let stateModules: ProductModuleLogs | null = null;
    // The modules whose default container this draft prefilled from the module's name (mockup v3).
    let prefilled: Set<string> = new Set();
    // The kinds the applications declare, per module and kind name (#2118 part 5c): of the product chosen in "State of",
    // or of every product of the type.
    let declared: Map<string, Map<string, DeclaredOnType>> = new Map();
    // The declared kinds switched off on the type (#2118 part 5e), in the draft: Save writes them with the tree.
    let switchedOff: SwitchedOffKind[] = [];
    // Why the host configuration of the product in "State of" is refused, per platform (refusedReasons).
    let refused: string[] = [];
    // Why the states of the product in "State of" (or of the products of the type) could not be read; null: they were.
    let statesFailure: string | null = null;

    // Drawn once: they do not depend on the type.
    byId('plKindNotYetBox').appendChild(computerLogsLine());
    byId('plKindCounters').appendChild(countersPlaceholder());

    // Something of the draft changed (true), or nothing is unsaved any more (false).
    function markDirty(next: boolean): void {
        dirty = next;
        show(dirtyNote, dirty);
        showSaveBar();
    }

    // Save writes the type's tree, or the sources of a product without a type. The bar (Save, "Applied on") shows with a
    // category open in an editable card, and otherwise only while something unsaved needs it.
    function showSaveBar(): void {
        const editable = currentKind() !== null || selectedDeclared !== null || selectedOwn !== null;
        show(saveBar, editable || dirty);
    }

    // The state of an owner's source for the product in "State of": a new one is not saved yet.
    function ownState(source: LogSource): SourceState {
        if (!source.id)
            return { state: 'notSent', detail: 'Not saved yet.', hosts: [] };

        if (stateProduct?.disabledTypeSourceIds?.includes(source.id))
            return { state: 'off', detail: `Switched off for ${stateProduct.productName}.`, hosts: [] };

        return sourceState(source, stateHosts);
    }

    // The owner's sources by module, in their order, as indexes into the draft.
    function ownGroups(): Map<string, number[]> {
        const groups = new Map<string, number[]>();

        ownSources.forEach((source, index) => {
            const module = source.module?.trim() ?? '';
            groups.set(module, [...groups.get(module) ?? [], index]);
        });

        return groups;
    }

    function addOwnSource(module: string, kind: string = 'journal'): void {
        ownSources.push(newSource(kind, module));
        markDirty(true);
        pick(null, null, ownSources.length - 1);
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

    // Only a category of files overrides a declared one, as on the server: a container category reads no folder.
    function isOverridden(moduleName: string, kindName: string): boolean {
        return modules.some(m => m.name === moduleName && m.kinds.some(k => k.name === kindName && !readsContainer(k)));
    }

    function pick(next: { module: number; kind: number } | null, nextDeclared: { module: string; kind: string } | null = null, nextOwn: number | null = null): void {
        selected = next;
        selectedDeclared = nextDeclared;
        selectedOwn = nextOwn;
        // The card is one for every category: the errors of the one left go with it.
        clearErrors(editor);
        renderAll();
    }

    // A category of a product without a type that reads a source: editable in its card, with one state.
    function ownKindRow(index: number, marked: boolean): HTMLElement {
        const source = ownSources[index];
        const kind = source.logKind?.trim() || '(new category)';

        return el('li', { className: `pl-tree-kind${selectedOwn === index ? ' pl-selected' : ''}`, attrs: { 'data-pl-own-kind': source.logKind ?? '', ...(source.id ? { 'data-pl-source': source.id } : {}) } },
            button(kind, 'pl-tree-pick', () => pick(null, null, index)),
            marked ? ownMarker() : null,
            sourceStateOnTree(ownState(source), refused));
    }

    // A category an application declares, on the tree: quietly marked "app", with one state: "overridden" where a category
    // set here of the name wins, "off" when switched off on the type, else its hosts' state for the product in "State of".
    function applicationKindRow(moduleName: string, kind: DeclaredOnType): HTMLElement {
        const overridden = isOverridden(moduleName, kind.name);
        const off = !overridden && isSwitchedOff(moduleName, kind.name);
        const active = selectedDeclared?.module === moduleName && selectedDeclared?.kind === kind.name;
        const where = [...kind.where];
        const state = overridden ? el('span', { className: `pl-state pl-state-muted ${ToneClasses.muted}`, text: 'overridden', attrs: { title: AlreadyOverridden } })
            : off ? el('span', { className: `pl-state pl-state-muted ${ToneClasses.muted}`, text: 'off', attrs: { title: 'Switched off on the type: read on no product of the type.' } })
                : kindStateOnTree(worstState(kind.states ?? []), refused);

        return el('li', {
            className: `pl-tree-kind${active ? ' pl-selected' : ''}${off ? ' pl-switched-off' : ''}${overridden ? ' pl-overridden' : ''}`,
            attrs: { 'data-pl-application-kind': kind.name },
        },
            button(kind.name, 'pl-tree-pick', () => pick(null, { module: moduleName, kind: kind.name })),
            appMarker(`Declared by the application of ${where.slice(0, MaxWhere).join(', ')}${where.length > MaxWhere ? ` and ${where.length - MaxWhere} more` : ''}`),
            state);
    }

    function renderTree(): void {
        clear(modulesList);

        if (statesFailure !== null)
            modulesList.appendChild(el('li', { className: 'pl-tree-note text-danger', attrs: { 'data-pl-states-failure': '' } }, `${statesFailure} `,
                button('Retry', 'btn btn-link btn-sm p-0 pl-small-link', () => void loadStates())));

        if (modules.length === 0 && declared.size === 0 && ownSources.length === 0)
            modulesList.appendChild(el('li', { className: 'pl-tree-note', text: 'No module yet.' }));

        modules.forEach((module, m) => {
            const kinds = el('ul', { className: 'list-unstyled mb-0 pl-tree-kinds' });
            const declaredHere = [...declared.get(module.name)?.values() ?? []];
            const ownHere = ownGroups().get(module.name) ?? [];

            if (module.kinds.length === 0 && declaredHere.length === 0 && ownHere.length === 0)
                kinds.appendChild(el('li', { className: 'pl-tree-note', text: 'No categories, not read' }));

            module.kinds.forEach((kind, k) => {
                const active = selected?.module === m && selected?.kind === k;
                // A container category's state is its module's containers' (containerModules), a file category's its folder row's.
                const kindState = readsContainer(kind)
                    ? stateModules?.containerModules?.find(c => c.module === module.name)?.kinds.find(s => s.kind === kind.name)
                    : fileKindState(module.name, kind.name);

                // The mark sits in the button, after the name, hidden from its accessible name.
                const pickKind = button(kind.name || '(unnamed)', 'pl-tree-pick', () => pick({ module: m, kind: k }));
                pickKind.appendChild(readsMark(kind));

                kinds.appendChild(el('li', { className: `pl-tree-kind${active ? ' pl-selected' : ''}`, attrs: { 'data-pl-kind': kind.name } },
                    pickKind,
                    kindStateOnTree(kindState, refused)));
            });

            // The kinds the applications declare for this module; one of the name of a kind set here is overridden by it.
            for (const kind of declaredHere)
                kinds.appendChild(applicationKindRow(module.name, kind));

            // The sources of a product without a type that name this module.
            for (const index of ownHere)
                kinds.appendChild(ownKindRow(index, true));

            const addKind = button('+ category', 'btn btn-link btn-sm p-0 pl-small-link', () => {
                module.kinds.push({ name: '', mask: '', parsing: null });
                markDirty(true);
                pick({ module: m, kind: module.kinds.length - 1 });
            }, 'Add a category to this module');
            const remove = button('', 'btn btn-link btn-sm p-0 text-body-secondary pl-small-link', () => {
                modules.splice(m, 1);
                markDirty(true);
                pick(null);
            }, `Remove the module ${module.name} and its categories`);
            remove.appendChild(el('i', { className: 'fa-solid fa-xmark', attrs: { 'aria-hidden': 'true' } }));
            remove.setAttribute('aria-label', `Remove the module ${module.name}`);

            modulesList.appendChild(el('li', { attrs: { 'data-pl-module': module.name } },
                moduleHeader(module.name, el('span', { className: 'pl-tree-actions' }, addKind, remove)),
                kinds));
        });

        // A module only the applications declare kinds for: read-only, quietly marked "app".
        for (const [moduleName, moduleKinds] of declared) {
            if (modules.some(m => m.name === moduleName))
                continue;

            modulesList.appendChild(el('li', { attrs: { 'data-pl-application-module': moduleName } },
                moduleHeader(moduleName, appMarker('Only an application declares this module; Override adds it to the tree.')),
                el('ul', { className: 'list-unstyled mb-0 pl-tree-kinds' }, ...[...moduleKinds.values()].map(kind => applicationKindRow(moduleName, kind)))));
        }

        // The modules of a typeless product's sources the tree has not drawn above, each with "+ category" for another source.
        for (const [moduleName, indexes] of ownGroups()) {
            if (modules.some(m => m.name === moduleName))
                continue;

            const addSource = button('+ category', 'btn btn-link btn-sm p-0 pl-small-link',
                () => addOwnSource(moduleName, ownSources[indexes[0]]?.kind ?? 'journal'), 'Add a category that reads a source to this module');

            modulesList.appendChild(el('li', { attrs: { 'data-pl-own-module': moduleName } },
                moduleHeader(moduleName || '(new module)', ownMarker(), el('span', { className: 'pl-tree-actions' }, addSource)),
                el('ul', { className: 'list-unstyled mb-0 pl-tree-kinds' }, ...indexes.map(index => ownKindRow(index, false)))));
        }

        // The product's conventions (the conventional folder, the containers convention) are not on the tree (mockup v3): the
        // conventional folder is a row of "Logs of a product".

        // The switched-off kinds not drawn above: no product shown declares them now (the module may declare them later), or
        // the tree has a kind of the name, which wins anyway. Each can be switched on again.
        const others = switchedOff.filter(k => !shownSwitchedOff(k));

        if (others.length > 0)
            modulesList.appendChild(el('li', { className: 'pl-tree-module fw-normal d-block', attrs: { 'data-pl-switched-off-others': '' } },
                el('div', { className: 'small text-body-secondary', text: 'Also switched off (no product shown declares them now, or a kind set here of the name wins):' }),
                el('ul', { className: 'list-unstyled mb-0 mt-1' },
                    ...others.map(k => el('li', { className: 'pl-switched-off d-flex flex-wrap gap-2 align-items-center', attrs: { 'data-pl-switched-off-kind': `${k.module}/${k.kind}` } },
                        el('span', { text: `${k.module} / ${k.kind}` }), switchedOffMark('switched off'),
                        isOverridden(k.module, k.kind) ? el('span', { className: 'small text-body-secondary', text: 'a kind set here of this name is read' }) : null,
                        el('span', { className: 'pl-kind-actions' }, switchOnButton(() => toggleSwitchedOff(k.module, k.kind))))))));
    }

    function isSwitchedOff(moduleName: string, kindName: string): boolean {
        return switchedOff.some(k => k.module === moduleName && k.kind === kindName);
    }

    // Whether a switched-off kind is drawn as a declared kind above: declared by a product shown and not overridden.
    function shownSwitchedOff(kind: SwitchedOffKind): boolean {
        return !!declared.get(kind.module)?.has(kind.kind) && !isOverridden(kind.module, kind.kind);
    }

    // Switch off and Switch on (#2118 part 5e) change the draft only; Save writes the list with the tree.
    function toggleSwitchedOff(moduleName: string, kindName: string): void {
        switchedOff = isSwitchedOff(moduleName, kindName)
            ? switchedOff.filter(k => k.module !== moduleName || k.kind !== kindName)
            : [...switchedOff, { module: moduleName, kind: kindName }];
        markDirty(true);
        renderAll();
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
        markDirty(true);
        pick({ module: m, kind: module.kinds.length - 1 });
    }

    // The card of a category an application declares: read-only, where it is declared, its masks and parsing, and what the
    // type may do with it (Override, Switch off or Switch on).
    function renderDeclared(moduleName: string, kind: DeclaredOnType): void {
        const overridden = isOverridden(moduleName, kind.name);
        const off = !overridden && isSwitchedOff(moduleName, kind.name);
        const state = worstState(kind.states ?? []);
        const where = [...kind.where];
        const shown = where.slice(0, MaxWhere).join(', ') + (where.length > MaxWhere ? ` and ${where.length - MaxWhere} more` : '');
        const readOnly = readOnlyField;

        clear(declaredView);
        declaredView.setAttribute('data-pl-declared-card', kind.name);
        // append() writes a null as the word "null".
        declaredView.append(...[
            el('div', { className: 'd-flex align-items-baseline justify-content-between gap-2 mb-1' },
                el('h6', { className: 'mb-0 pl-card-title' }, moduleName, el('span', { className: 'text-body-secondary fw-normal', text: ' / ' }), kind.name),
                overridden || off ? null : countersPlaceholder()),
            el('div', { className: 'small text-body-secondary mb-2', attrs: { 'data-pl-declared-where': '' }, text: `Declared by the application: ${shown}` }),
            overridden ? el('div', { className: 'small mb-2' }, overriddenMark('overridden: set here wins')) : null,
            off ? el('div', { className: 'small mb-2' }, switchedOffMark('switched off')) : null,
            !overridden && !off && state
                ? el('div', { className: `small mb-2 ${ToneClasses[countTone(state.state, state.detail, state.hosts, refused)]}`, attrs: { 'data-pl-declared-hosts': '' },
                    text: [state.hosts.length === 0 ? StateNames[state.state ?? ''] : hostsOk(state), state.state === 'read' ? null : state.detail].filter(Boolean).join(': ') })
                : null,
            !overridden && !off && kind.declarations.size > 1
                ? el('div', { className: 'small text-body-secondary mb-2', attrs: { 'data-pl-override-first': '' },
                    text: `declared in ${kind.declarations.size} ways: Override copies the first (mask ${kind.first.mask})` })
                : null,
            el('div', { className: 'row g-2' }, readOnly('Category (kind)', kind.name), readOnly('Files to read', [...kind.masks].join(', '))),
            el('hr', { className: 'my-3' }),
            kind.first.startPattern ? el('div', { className: 'small text-body-secondary mb-1', text: 'A record starts with' }) : null,
            kind.first.startPattern ? el('pre', { className: 'small pl-declared-vrl', text: kind.first.startPattern }) : null,
            kind.first.vrl ? el('div', { className: 'small text-body-secondary mb-1', text: 'VRL' }) : null,
            kind.first.vrl ? el('pre', { className: 'small pl-declared-vrl', text: kind.first.vrl }) : null,
            !kind.first.startPattern && !kind.first.vrl ? el('div', { className: 'small text-body-secondary mb-2', text: 'No parsing: lines are stored as they are.' }) : null,
            ownerProduct
                ? el('div', { className: 'small text-body-secondary', text: 'Override and Switch off are set on a type: make a type from this product first.' })
                : applicationKindActions(overridden, off, () => override(moduleName, kind), () => toggleSwitchedOff(moduleName, kind.name)),
        ].filter((node): node is HTMLElement => node !== null));
    }

    // The state of the source in the card, drawn again when the states are read.
    const ownStateBox = el('div');

    function renderOwnState(index: number): void {
        const state = ownState(ownSources[index]);
        ownStateBox.replaceChildren(
            el('div', { className: 'd-flex align-items-baseline gap-2 mb-1', attrs: { 'data-pl-own-state': '' } }, el('span', { className: 'pl-label mb-0', text: 'State' }), stateText(state.state, state.detail, refused)),
            el('div', { className: 'pl-muted pl-small text-break mb-2', text: stateProduct && state.detail ? `On ${stateProduct.productName}: ${state.detail}` : state.detail }));
    }

    // The card of a typeless product's source: edited in the draft; Save writes it with the product's other sources.
    function renderOwn(index: number): void {
        const source = ownSources[index];
        // A product's write holds its convention entries first (ownerSourcesForWrite): the error keys count them.
        const offset = ownerProduct ? conventionEntries().length : 0;

        clear(ownView);
        renderOwnState(index);
        ownView.appendChild(sourceCard({
            source,
            errorKey: `sources[${index + offset}]`,
            ownerLabel: ownerProduct ? `This product (${ownerProduct.productName})` : `Product type ${type?.name ?? ''}`,
            state: ownStateBox,
            note: ownerProduct ? el('div', { className: 'small text-body-secondary mb-2', attrs: { 'data-pl-parsing-on-type': '' },
                text: 'Parsing is set on a type: make a type from this product to parse its lines.' }) : null,
            onChange: titleChanged => {
                markDirty(true);

                if (titleChanged)
                    renderTree();
            },
            onRemove: () => {
                ownSources.splice(index, 1);
                markDirty(true);
                pick(null);
            },
        }));
    }

    function renderEditor(): void {
        const kind = currentKind();
        const declaredKind = !kind && selectedDeclared ? declared.get(selectedDeclared.module)?.get(selectedDeclared.kind) ?? null : null;
        const own = !kind && !declaredKind && selectedOwn !== null && ownSources[selectedOwn] ? selectedOwn : null;

        if (!declaredKind)
            selectedDeclared = null;

        selectedOwn = own;
        // A field of the card that is not shown carries no error key: an error of a category or module not open goes to
        // the summary instead of a hidden field.
        for (const field of [name, mask, readsFrom, defaultName, defaultMatch])
            field.removeAttribute('data-error-key');

        show(editor, !!kind);
        show(declaredView, !!declaredKind);
        show(ownView, own !== null);

        // A card that is not shown keeps no fields: a removed source's error keys must not take another source's errors.
        if (own === null)
            clear(ownView);

        show(emptyNote, !kind && !declaredKind && own === null);
        showSaveBar();

        if (own !== null)
            renderOwn(own);

        if (declaredKind && selectedDeclared)
            renderDeclared(selectedDeclared.module, declaredKind);

        if (!kind || !selected)
            return;

        renderTitle();
        name.value = kind.name;

        // Mockup v3 (#2118, 2026-12-15): a file category names files under the module's root folder, a container category
        // reads the module's containers; under each, what that is on the product in "State of".
        const container = readsContainer(kind);
        const key = `modules[${selected.module}].kinds[${selected.kind}]`;
        name.setAttribute('data-error-key', `${key}.name`);
        readsFrom.setAttribute('data-error-key', `${key}.readsFrom`);

        if (!container)
            mask.setAttribute('data-error-key', `${key}.mask`);

        readsFrom.value = container ? 'container' : 'files';
        mask.value = kind.mask ?? '';
        show(filesBox, !container);
        show(containersBox, container);
        renderDefaults();
        renderOnLines();
        fillSelect(parsingSelect, parsings.map(p => ({ value: p.name, text: p.name })), kind.parsing, '(no parsing: lines are stored as they are)');

        const parsing = parsingOf(kind);
        show(parsingFields, !!parsing);
        const users = parsing ? usersOf(parsing.name) : 0;
        setText(usedBy, parsing ? `used by ${users} ${users === 1 ? 'category' : 'categories'}` : '');

        if (parsing) {
            parsingName.value = parsing.name;
            start.value = parsing.startPattern ?? '';
            vrl.value = parsing.vrl ?? '';
        }

        renderStartNote();
    }

    // What the server says of the category on the product in "State of" (kinds[].note): on a container category, that the
    // hosts do not apply the start pattern to containers yet.
    function renderStartNote(): void {
        const kind = currentKind();
        const note = kind && readsContainer(kind) ? stateModules?.containerModules?.find(c => c.module === modules[selected!.module]?.name)?.kinds.find(k => k.kind === kind.name)?.note : null;
        setText(startNote, note ?? '');
        show(startNote, !!note);
    }

    // "<module> / <category>" over the card of a category set here, following its name as it is typed.
    function renderTitle(): void {
        const kind = currentKind();
        const title = byId('plKindTitle');
        clear(title);

        if (kind && selected)
            title.append(modules[selected.module].name, el('span', { className: 'text-body-secondary fw-normal', text: ' / ' }), kind.name || '(new category)');
    }

    // The module's default container on top of the card, while the module has a container category (mockup v3).
    function renderDefaults(): void {
        const module = selected ? modules[selected.module] : null;
        const shown = !!module && module.kinds.some(readsContainer);
        show(defaultsBox, shown);

        if (!module || !shown)
            return;

        setText(byId('plKindDefaultsHead'), `Module ${module.name}: where its logs are, by default`);
        defaultName.value = module.defaultContainer?.name ?? '';
        defaultMatch.value = module.defaultContainer?.prefix ? 'prefix' : 'exact';
        defaultName.setAttribute('data-error-key', `modules[${selected!.module}].defaultContainer.name`);
        defaultMatch.setAttribute('data-error-key', `modules[${selected!.module}].defaultContainer.prefix`);
        show(defaultPrefilled, prefilled.has(module.name));
    }

    // "On <product>": what the open category reads on the product in "State of", from its module table: the full paths
    // under the module's root folder, or the containers it reads (its own, else the type's default).
    function renderOnLines(): void {
        const kind = currentKind();
        const moduleName = selected ? modules[selected.module]?.name ?? '' : '';
        const product = stateModules;
        clear(filesOn);
        clear(containersOn);
        setText(containersNote, `The product's containers for ${moduleName}, or the default container above. Read on Linux hosts only.`);

        if (!kind)
            return;

        if (!product) {
            const none = !stateOf.value ? 'Choose a product in "State of" to see what it reads.'
                : statesFailure ?? 'Reading what it is on the product in "State of"\u2026';
            setText(filesOn, none);
            setText(containersOn, none);
            return;
        }

        const on = el('span', { className: 'pl-muted', text: `On ${product.productName}: ` });

        if (!readsContainer(kind)) {
            const own = product.modules.find(m => m.module === moduleName && m.origin !== 'collector');
            const reported = readReported(product.modules.filter(m => m.module === moduleName && m.origin === 'collector'));

            if (own)
                filesOn.append(on, el('span', { className: 'pl-chip' }, pathNode(own.folder, kind.mask ?? '')), ' ', hereMark(`entered on ${product.productName}`, `${readOnText(own.readOnHosts ?? null)}.`));
            else if (reported.length > 0)
                filesOn.append(on, ...reported.flatMap(r => [el('span', { className: 'pl-chip' }, pathNode(r.folder, kind.mask ?? '')),
                    hereMark(r.host ? `reported from ${r.host}` : 'reported for every host', 'Reported by the module through its collector.'), ' ']));
            else
                filesOn.append(on, el('span', { className: 'text-danger', attrs: { 'data-pl-no-folder': '' }, text: `${product.productName} has no folder for this module` }));

            return;
        }

        const state = product.containerModules?.find(c => c.module === moduleName);
        const read = (state?.containers ?? []).map(c => ({ name: c.name, prefix: !!c.prefix }));

        if (read.length === 0) {
            containersOn.append(on, el('span', { attrs: { 'data-pl-no-containers': '' }, text: `${product.productName} lists no containers for this module` }));
            return;
        }

        containersOn.append(on, ...read.map(containerChip), ' ',
            state?.setBy === 'type' ? defaultMark(null, 'default from type') : hereMark(`entered on ${product.productName}`));
    }

    // The state of a file category on the tree: over the module's rows that are read (an administrator's row, else the
    // reported rows readReported keeps, as the card's "On" line), the worst state wins and every host counts.
    function fileKindState(moduleName: string, kindName: string): ModuleKindState | undefined {
        const rows = states.get(moduleName) ?? [];
        const own = rows.filter(r => r.origin !== 'collector');
        const active = own.length > 0 ? own : readReported(rows.filter(r => r.origin === 'collector'));
        const found = active.flatMap(r => r.kinds.filter(s => s.kind === kindName && s.origin !== 'application'));
        const worst = worstState(found);

        return worst && { ...worst, detail: found.filter(k => k.state === worst.state).map(k => k.detail).filter(Boolean).join('; ') || null };
    }

    function renderAll(): void {
        renderTree();
        renderEditor();
    }

    name.addEventListener('input', () => {
        const kind = currentKind();

        if (kind) {
            kind.name = name.value.trim();
            markDirty(true);
            renderTree();
            renderTitle();
        }
    });

    mask.addEventListener('input', () => {
        const kind = currentKind();

        if (kind && !readsContainer(kind)) {
            kind.mask = mask.value.trim();
            markDirty(true);
            renderTree();
            renderOnLines();
        }
    });

    // Files or Container: a module's first container category prefills its default container from the module's name.
    readsFrom.addEventListener('change', () => {
        const kind = currentKind();

        if (!kind || !selected)
            return;

        const module = modules[selected.module];
        const hadContainer = module.kinds.some(k => k !== kind && readsContainer(k));
        kind.readsFrom = readsFrom.value;

        if (readsContainer(kind) && !hadContainer && !module.defaultContainer?.name) {
            module.defaultContainer = { name: module.name, prefix: false };
            prefilled.add(module.name);
        }

        markDirty(true);
        renderAll();
    });

    defaultName.addEventListener('input', () => {
        const module = selected ? modules[selected.module] : null;

        if (!module)
            return;

        module.defaultContainer = { name: defaultName.value.trim(), prefix: defaultMatch.value === 'prefix' };
        prefilled.delete(module.name);
        show(defaultPrefilled, false);
        markDirty(true);
    });

    defaultMatch.addEventListener('change', () => {
        const module = selected ? modules[selected.module] : null;

        if (!module)
            return;

        module.defaultContainer = { name: defaultName.value.trim(), prefix: defaultMatch.value === 'prefix' };
        markDirty(true);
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
        markDirty(true);
        pick(null);
    });

    // "+ Add module", a quiet last row of the tree, opens the name in place; Add puts the module in the draft.
    function showNewModule(open: boolean): void {
        show(newModuleBox, open);
        show(newModuleToggle, !open);

        if (open)
            newModule.focus();
        else
            newModule.value = '';
    }

    newModuleToggle.addEventListener('click', () => showNewModule(true));
    byId('plKindAddModuleCancel').addEventListener('click', () => showNewModule(false));
    newModule.addEventListener('keydown', event => {
        if (event.key === 'Enter')
            byId('plKindAddModule').click();
        else if (event.key === 'Escape')
            showNewModule(false);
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
        showNewModule(false);
        markDirty(true);
        renderAll();
    });

    // The product's convention entries (the conventional root, the containers convention, when listed): kept as they are
    // when its own sources are written.
    function conventionEntries(): LogSource[] {
        return (ownerProduct?.sources ?? []).filter(source => source.id === 'convention:root' || source.id === 'convention:containers');
    }

    // The tree, with the parsings some kind chose (a parsing no kind chooses is dropped) and the switched-off kinds; or the
    // sources of a product without a type, through SetProductSources (its convention entries first, unchanged). A type's
    // sources outside its modules are not written here: they are edited under "Advanced settings".
    byId('plKindSave').addEventListener('click', () => void busy(async () => {
        if (type) {
            // As typed (the fields trim what is typed) or as stored: a value nobody edited is sent back unchanged.
            const used = new Set(modules.flatMap(m => m.kinds.map(k => k.parsing)).filter(p => !!p));
            const result = await post<ProductType>('SetProductTypeModules', { name: type.name }, {
                modules: modules.map(m => ({
                    name: m.name,
                    kinds: m.kinds.map(k => ({ name: k.name, mask: readsContainer(k) ? null : k.mask ?? '', parsing: k.parsing, readsFrom: k.readsFrom })),
                    ...defaultOfWrite(m),
                })),
                parsings: parsings.filter(p => used.has(p.name)),
                switchedOffKinds: switchedOff,
                expectedRevision: type.revision,
            });

            if (failed(result))
                reportFailure([tree, editor], result, summary);
            else
                apply(result.data);
        }
        else if (ownerProduct) {
            const result = await post<ProductLogs>('SetProductSources', { productId: ownerProduct.productId }, {
                sources: [...conventionEntries(), ...ownSources],
                disabledTypeSourceIds: ownerProduct.disabledTypeSourceIds ?? [],
                expectedRevision: ownerProduct.revision,
            });

            if (failed(result))
                reportFailure([tree, ownView], result, summary);
            else
                openProductAnswer(result.data);
        }
    }));

    // What the tab shows now: a type, a product without one, or (both null) nothing. A new draft each time.
    function reset(nextType: ProductType | null, nextProduct: ProductLogs | null): void {
        type = nextType;
        ownerProduct = nextProduct;
        modules = (type?.modules ?? []).map(m => ({ name: m.name, kinds: m.kinds.map(k => ({ ...k })), defaultContainer: m.defaultContainer ? { ...m.defaultContainer } : null }));
        parsings = (type?.parsings ?? []).map(p => ({ ...p }));
        switchedOff = (type?.switchedOffKinds ?? []).map(k => ({ ...k }));
        ownSources = (ownerProduct?.sources ?? []).filter(source => source.id !== 'convention:root' && source.id !== 'convention:containers').map(source => ({ ...source }));
        prefilled = new Set();
        selected = null;
        selectedDeclared = null;
        selectedOwn = null;
        clearErrors([tree, card], summary);
        markDirty(false);
        show(layout, !!type || !!ownerProduct);
        show(stateBox, !!type || !!ownerProduct);
        show(typeBadge, !!type || !!ownerProduct);
        show(productBox, !!ownerProduct);
        show(makeTypeBox, false);
        show(makeTypeToggle, true);
        show(addSource, !!ownerProduct);
        renderOutsideModules(type);
        showNewModule(false);
        setText(applied, '');
        void loadStates();
    }

    function apply(next: ProductType): void {
        // "State of" opens at the type's first product (owner, 2026-12-12); a choice made on the same type is kept.
        const sameType = type?.name === next.name;
        const products = data.products.filter(p => next.productIds.includes(p.productId));
        const keep = products.some(p => p.productId === stateOf.value) ? stateOf.value : sameType ? null : products[0]?.productId ?? null;
        fillSelect(stateOf, products.map(p => ({ value: p.productId, text: p.productName })), keep, '(no product)');
        stateOf.disabled = false;
        setText(typeBadge, `Product type \u00b7 ${plural(next.productIds.length, 'product')}`);
        reset(next, null);
        void loadApplied(next);
    }

    // A type's sources outside its modules (old data: journal units, folders, containers the type read before modules held
    // them) are not on the tree (mockup v3). They are named under the tree and edited under "Advanced settings" (the Sources
    // section of the Product types tab).
    function renderOutsideModules(next: ProductType | null): void {
        const outside = next?.sources ?? [];
        clear(outsideModules);
        show(outsideModules, !!next && outside.length > 0);

        if (!next || outside.length === 0)
            return;

        const named = outside.slice(0, MaxWhere).map(source => `${source.module || '-'} / ${source.logKind || source.kind}`).join(', ')
            + (outside.length > MaxWhere ? ` and ${outside.length - MaxWhere} more` : '');
        outsideModules.append(`The type also reads ${plural(outside.length, 'source')} outside its modules (${named}): see `,
            el('a', { className: 'pl-small-link', text: 'Advanced settings',
                attrs: { href: `/ProductLogs?tab=types&type=${encodeURIComponent(next.name)}&section=sources`, 'data-pl-outside-link': '' } }),
            '.');
    }

    // "Applied on N of M products": the products of the type whose every host that ships their logs runs the configuration
    // composed now (the hosts card of "Logs of a product", read for each product).
    const StatesReadsAtOnce = 4;

    async function loadApplied(of: ProductType): Promise<void> {
        const products = of.productIds;
        setText(applied, products.length === 0 ? 'No product has this type yet' : '');
        applied.title = 'Products whose every host that ships their logs runs the configuration composed now.';

        if (products.length === 0)
            return;

        const results = await readEach<ProductHosts>('Hosts', products);

        // Read beside the usable tab: another type, or this one saved, may be open by now.
        if (type !== of)
            return;

        const count = results.filter(r => !failed(r) && (r.data.shippingHosts ?? []).length > 0 && r.data.shippingHosts.every(h => h.state === 'applied')).length;
        const unread = results.filter(failed).length;
        setText(applied, `Applied on ${count} of ${plural(products.length, 'product')}${unread > 0 ? ` (${unread} could not be read)` : ''}`);
    }

    // One read per product, at most a few at a time: a type may be shared by many products.
    async function readEach<T>(action: string, productIds: string[]): Promise<Awaited<ReturnType<typeof get<T>>>[]> {
        const results: Awaited<ReturnType<typeof get<T>>>[] = [];

        for (let i = 0; i < productIds.length; i += StatesReadsAtOnce)
            results.push(...await Promise.all(productIds.slice(i, i + StatesReadsAtOnce).map(id => get<T>(action, { productId: id }))));

        return results;
    }

    // The read loadStates began last: the tab stays usable meanwhile, so another selection may begin another.
    let statesRead = 0;

    // The states of the product chosen in "State of", and the kinds the applications declare: of that product, or, with
    // none chosen, of every product of the type (#2118 part 5c). A slow host report must not lock the tab, so they are read
    // beside it: what was gathered goes at once, with the controls that act on it (a declared kind's Override and Switch
    // off, "Move to the type"), and comes back with the answers.
    async function loadStates(): Promise<void> {
        const read = ++statesRead;
        const productId = stateOf.value;
        const products = productId ? [productId] : type?.productIds ?? [];
        const openDeclared = selectedDeclared;
        states = new Map();
        stateModules = null;
        declared = new Map();
        refused = [];
        stateProduct = null;
        stateHosts = null;
        statesFailure = null;
        show(moveNotice, false);
        renderAll();

        if (products.length === 0)
            return;

        // The chosen product's sources, with their states from its hosts' last reports.
        const sourcesRead = productId
            ? Promise.all([get<ProductHosts>('Hosts', { productId }), get<ProductLogs>('Product', { productId })])
            : Promise.resolve(null);

        const results = await readEach<ProductModuleLogs>('ProductModules', products);
        const sourcesAnswer = await sourcesRead;

        if (read !== statesRead)
            return;

        const unread = [...results, ...sourcesAnswer ?? []].filter(failed);

        if (unread.length > 0)
            statesFailure = productId ? `The state of ${stateOf.selectedOptions[0]?.text ?? 'the product'} could not be read: ${unread[0].message}`
                : `${plural(unread.length, 'product')} of the type could not be read: what their applications declare is not shown. ${unread[0].message}`;

        if (sourcesAnswer && !failed(sourcesAnswer[1])) {
            const [hosts, product] = sourcesAnswer;
            stateHosts = failed(hosts) ? null : hosts.data;
            stateProduct = product.data;
            refused = refusedReasons(stateHosts);
            showMoveNotice(product.data);
        }

        for (const result of results) {
            if (failed(result))
                continue;

            if (productId)
                stateModules = result.data;

            for (const module of result.data.modules) {
                if (productId)
                    states.set(module.module, [...states.get(module.module) ?? [], module]);

                if (module.origin !== 'collector')
                    continue;

                const where = module.host ? `${result.data.productName} (${module.host})` : result.data.productName;

                // With a folder entered for the module, the kinds declared with this row are read there, and the
                // administrator's row has their states. A row set aside for the module's per-host rows, or refused, is not read.
                const ofModule = result.data.modules.filter(m => m.module === module.module);
                const entered = ofModule.find(m => m.origin !== 'collector') ?? null;

                if (!readReported(ofModule.filter(m => m.origin === 'collector')).includes(module))
                    continue;

                for (const kind of module.declaredKinds ?? []) {
                    const read = declaredKindState(module, entered, kind.name);

                    // Only what the server reads, or would read but for the type's kind of the name or its Switch off (part 5e).
                    if (!read && !kind.overriddenByType && !kind.switchedOffByType)
                        continue;

                    if (!declared.has(module.module))
                        declared.set(module.module, new Map());

                    const byName = declared.get(module.module)!;
                    const entry = byName.get(kind.name)
                        ?? { name: kind.name, masks: new Set<string>(), first: kind, declarations: new Set<string>(), where: new Set<string>(), states: productId ? [] : null };
                    entry.masks.add(kind.mask);
                    entry.declarations.add(JSON.stringify([kind.mask, kind.startPattern || null, kind.vrl || null]));
                    entry.where.add(where);
                    // Each host's row reads its own source: the kind's state is the worst of all the rows that read it.
                    if (read)
                        entry.states?.push({ ...read, readOnHost: module.host });

                    byName.set(kind.name, entry);
                }
            }
        }

        // What is open stays as it is being edited: only what the states say is drawn again.
        renderTree();

        if (currentKind()) {
            renderOnLines();
            renderStartNote();
        }
        else if (selectedOwn !== null)
            renderOwnState(selectedOwn);
        else {
            selectedDeclared ??= openDeclared;
            renderEditor();
        }
    }

    // A product with a type has no sources of its own (owner, 2026-12-13): one that still has some is told so, with a
    // button that moves them into its type under the same ids. A type other products have refuses it, and says why. They
    // are moved into the product's type, so nothing is offered once that is not the type open here.
    function showMoveNotice(product: ProductLogs): void {
        const own = (product.sources ?? []).filter(source => source.id !== 'convention:root' && source.id !== 'convention:containers');
        show(moveNotice, !!type && product.productType === type.name && own.length > 0);

        setText(byId('plKindMoveNoticeText'), `${product.productName} still has ${plural(own.length, 'source')} of its own `
            + `(${own.map(source => `${source.module ?? ''} / ${source.logKind ?? source.kind}`).join(', ')}). `
            + `Its hosts still read them; move them into the type ${type?.name}, where they are edited under Advanced settings.`);
        moveNotice.setAttribute('data-pl-move-product', product.productId);
    }

    byId('plKindMoveToType').addEventListener('click', () => {
        const product = stateProduct;

        if (!product || !type)
            return;

        if (dirty && !window.confirm('The open type has unsaved changes. Moving drops them. Go on?'))
            return;

        const typeName = type.name;

        void busy(async () => {
            // What the notice names is what is moved, and where: read again, as the other tab may have changed it since.
            const now = await get<ProductLogs>('Product', { productId: product.productId });

            if (failed(now)) {
                reportFailure(moveNotice, now, summary);
                return;
            }

            if (now.data.revision !== product.revision || now.data.productType !== typeName) {
                stateProduct = now.data;
                showMoveNotice(now.data);
                showSummary(summary, now.data.productType === typeName ? `${now.data.productName} changed meanwhile: nothing was moved. Look at what it has now and move it again.`
                    : `${now.data.productName} has ${now.data.productType ? `the product type ${now.data.productType}` : 'no product type'} now: nothing was moved.`, []);
                return;
            }

            const result = await post<ProductLogs>('MoveSourcesToType', { productId: product.productId },
                { expectedRevision: product.revision, expectedTypeRevision: product.productTypeRevision });

            if (failed(result))
                reportFailure(moveNotice, result, summary);
            else
                await open(typeName);
        });
    });

    // A product without a type: the same editor over its own sources; "State of" is the product itself.
    function openProductAnswer(product: ProductLogs): void {
        fillSelect(stateOf, [{ value: product.productId, text: product.productName }], product.productId);
        stateOf.disabled = true;
        setText(typeBadge, 'Product without a type');
        reset(null, product);
        show(newModuleToggle, false);
    }

    // Opens a value of the select: a product type, a product without one, or nothing. What was open stays, disabled, until
    // the answer takes its place; after a failed read nothing of it is left.
    async function open(value: string | null): Promise<void> {
        const productId = value?.startsWith(ProductPrefix) ? value.slice(ProductPrefix.length) : null;
        const advanced = byId<HTMLAnchorElement>('plKindAdvanced');
        show(advanced, !!value && !productId);
        show(noType, !value);
        show(failure, false);

        if (!value) {
            reset(null, null);
            return;
        }

        advanced.href = `/ProductLogs?tab=types&type=${encodeURIComponent(value)}`;

        const result: ApiResult<ProductLogs | ProductType> = productId ? await get<ProductLogs>('Product', { productId }) : await get<ProductType>('ProductType', { name: value });

        if (failed(result)) {
            fillSelect(stateOf, [], null);
            reset(null, null);
            showRetry(failure, `${productId ? 'The product' : `The product type ${value}`} could not be read: ${result.message}`, () => void busy(() => open(value)));
        }
        else if (!productId)
            apply(result.data as ProductType);
        else if ((result.data as ProductLogs).productType) {
            // A type was given to it meanwhile: its type is the editor now.
            const typeName = (result.data as ProductLogs).productType!;
            fillTypes(typeName);
            await open(typeName);
        }
        else
            openProductAnswer(result.data as ProductLogs);
    }

    // The product types, then the products without a type (owner, 2026-12-13): such a product owns what it reads.
    function fillTypes(selected: string | null): void {
        clear(typeSelect);
        typeSelect.appendChild(el('option', { text: 'Choose a product type', attrs: { value: '' } }));
        typeSelect.appendChild(el('optgroup', { attrs: { label: 'Product types' } },
            ...data.productTypes.map(t => el('option', { text: t, attrs: { value: t } }))));

        const typeless = data.products.filter(p => !p.productType);

        if (typeless.length > 0)
            typeSelect.appendChild(el('optgroup', { attrs: { label: 'Products without a type', 'data-pl-typeless': '' } },
                ...typeless.map(p => el('option', { text: p.productName, attrs: { value: `${ProductPrefix}${p.productId}` } }))));

        typeSelect.value = selected ?? '';
    }

    // "Make a type from this product": a new type takes the product's own sources under the same ids (MakeProductType);
    // it opens with "State of" the product, whose categories are the type's now.
    makeTypeToggle.addEventListener('click', () => {
        clearErrors(makeTypeBox);
        show(makeTypeToggle, false);
        show(makeTypeBox, true);
        makeTypeName.focus();
    });

    byId('plKindMakeTypeCancel').addEventListener('click', () => {
        makeTypeName.value = '';
        clearErrors(makeTypeBox, summary);
        show(makeTypeBox, false);
        show(makeTypeToggle, true);
    });

    byId('plKindMakeType').addEventListener('click', () => {
        const product = ownerProduct;

        if (!product)
            return;

        if (dirty && !window.confirm('The product has unsaved changes. Making a type drops them. Go on?'))
            return;

        void busy(async () => {
            const name = makeTypeName.value.trim();
            const result = await post<ProductLogs>('MakeProductType', { productId: product.productId }, { name, description: null, expectedRevision: product.revision });

            if (failed(result)) {
                reportFailure(makeTypeBox, result, summary);
                return;
            }

            makeTypeName.value = '';

            if (!data.productTypes.includes(name))
                data.productTypes = [...data.productTypes, name].sort();

            const item = data.products.find(p => p.productId === product.productId);

            if (item)
                item.productType = result.data.productType;

            fillTypes(name);
            await open(name);
        });
    });

    // "+ Add source" is a typeless product's: a type reads through its modules.
    addSource.addEventListener('click', () => {
        if (ownerProduct)
            addOwnSource('');
    });

    // A product type made here, as the Product types tab makes it (CreateProductType), and opened.
    newTypeToggle.addEventListener('click', () => {
        clearErrors(newTypeBox);
        show(newTypeToggle, false);
        show(newTypeBox, true);
        newTypeName.focus();
    });

    byId('plKindNewTypeCancel').addEventListener('click', () => {
        newTypeName.value = '';
        clearErrors(newTypeBox, summary);
        show(newTypeBox, false);
        show(newTypeToggle, true);
    });

    byId('plKindCreateType').addEventListener('click', () => {
        if (dirty && !window.confirm('The open type has unsaved changes. Drop them?'))
            return;

        void busy(async () => {
            const result = await post<ProductType>('CreateProductType', {}, { name: newTypeName.value.trim(), description: null });

            if (failed(result)) {
                reportFailure(newTypeBox, result, summary);
                return;
            }

            clearErrors(newTypeBox, summary);
            newTypeName.value = '';
            show(newTypeBox, false);
            show(newTypeToggle, true);

            if (!data.productTypes.includes(result.data.name))
                data.productTypes = [...data.productTypes, result.data.name].sort();

            fillTypes(result.data.name);
            await open(result.data.name);
        });
    });

    // Without type= the only product type opens, as if it were given; with several, one is chosen.
    fillTypes(data.typeName ?? (data.productTypes.length === 1 ? data.productTypes[0] : null));
    const openSelected = () => busy(() => open(typeSelect.value || null));
    typeSelect.addEventListener('change', () => void openSelected());
    stateOf.addEventListener('change', () => void loadStates());

    // Reopening the tab keeps an unsaved tree.
    return {
        isDirty: () => dirty,
        load: async () => {
            if (dirty)
                return;

            // Types and products may have changed on the other tabs.
            fillTypes(typeSelect.value);
            await openSelected();
        },
    };
}
