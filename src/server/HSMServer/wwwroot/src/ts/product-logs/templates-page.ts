// The product logs page (#2118, mockup v4, owner 2026-12-17): the Products grid and the Templates tab. Every name and
// path is written as text. A product without a template says so; its own one is made with the first module written to it.

import { ApiFail, ApiResult, failed, get, PageData, post } from './api';
import { byId, clear, el, setLogsAddress, setText, show } from './dom';

interface ProductRow {
    productId: string;
    productName: string;
    template: string;
    templateNotMade: boolean;
    state: string;
    tone: string;
    logsUrl: string | null;
    logsInUse: boolean;
}

interface Grid {
    templates: string[];
    products: ProductRow[];
}

interface Details {
    productId: string;
    productName: string;
    template: string;
    templateNotMade: boolean;
    modules: { module: string; source: string; place: string | null; files: { name: string; path: string }[]; state: string; detail: string | null; tone: string; note: string | null; storedElsewhere: boolean;
        allow: { host: string; where: string; command: string }[] }[];
    hosts: { name: string; state: string; tone: string }[];
    logsUrl: string | null;
}

// What the log store says, asked for after the page is shown: errors of the last 24 hours, and a product's modules' last lines.
interface Activity {
    available: boolean;
    products: { productId: string; errors: number; errorsUrl: string | null }[];
    modules: { module: string; errors: number; errorsUrl: string | null; lastLine: string | null; lastLineKnown: boolean }[];
}

interface Source {
    name: string | null;
    mask: string | null;
    startPattern: string | null;
    vrl: string | null;
    oldName?: string | null;
}

interface Module {
    name: string;
    docker: boolean;
    systemLog: boolean;
    place: string | null;
    sources: Source[];
}

interface Template {
    name: string;
    revision: number;
    notMade: boolean;
    productId: string | null;
    usedBy: string[];
    modules: Module[];
}

const Suffix = ' template';
const NoTemplate = 'No template';
const DockerHint = 'Docker is read on Linux hosts only.';
const FolderHint = 'A folder inside the one the module reports; empty: that folder itself. Each source below reads its files there.';

const SystemHint = "The computer's own log. Linux: the system journal. Windows: Event Log, System and Application.";
const Elsewhere = 'Its lines are stored in another product';
const PlaceTags: Record<string, string> = { folder: 'Folder', docker: 'Docker', system: 'System log' };

// What the card shows: a module (index into the template's modules; -1 a new one) and one of its sources (-1 a new one).
interface Selection {
    module: number;
    source: number;
}

// How long ago a time was, in one short word.
function ago(time: string): string {
    const minutes = Math.floor((Date.now() - new Date(time).getTime()) / 60000);

    if (minutes < 1)
        return 'just now';

    if (minutes < 60)
        return `${minutes} min ago`;

    const hours = Math.floor(minutes / 60);

    if (hours < 24)
        return `${hours} h ago`;

    const days = Math.floor(hours / 24);

    return days === 1 ? '1 day ago' : `${days} days ago`;
}

export function initTemplatesPage(data: PageData): void {
    const error = byId('plError');
    let grid: Grid = { templates: [], products: [] };
    let template: Template | null = null;
    let selection: Selection | null = null;

    function setError(text: string | null): void {
        setText(error, text);
        show(error, !!text);
    }

    function report(result: ApiFail): void {
        setError(result.message || 'The server refused the change.');
    }


    // === Tabs ===

    function showTab(templates: boolean): void {
        byId('plTabProducts').classList.toggle('active', !templates);
        byId('plTabTemplates').classList.toggle('active', templates);
        show(byId('plProducts'), !templates);
        show(byId('plTemplates'), templates);
        setError(null);
    }

    byId('plTabProducts').addEventListener('click', () => { showTab(false); void loadGrid(); });
    byId('plTabTemplates').addEventListener('click', () => showTab(true));


    // === Products ===

    // The cell of a number of errors: a link to exactly these lines when HSM shows them.
    function fillErrors(cell: HTMLElement, errors: number, url: string | null, of: string): void {
        clear(cell);

        if (errors === 0) {
            cell.append(el('span', { className: 'muted', text: '0' }));
            return;
        }

        const count = el('a', { className: 'pl-errors', text: errors.toLocaleString('en-US'),
            attrs: { target: '_blank', rel: 'noopener', title: `Open the errors of ${of} of the last 24 hours` } });

        if (setLogsAddress(count, url))
            cell.append(count);
        else
            cell.append(el('span', { className: 'pl-errors', text: count.textContent ?? '' }));
    }

    // A dash with its reason: a number that is not known, or not this product's, is never shown as zero.
    function fillUnknown(cell: HTMLElement, reason = 'The log store did not answer'): void {
        clear(cell);
        cell.append(el('span', { className: 'muted', text: '\u2014', attrs: { title: reason } }));
    }

    async function activityOf(productId?: string): Promise<Activity> {
        const result = await get<Activity>('Activity', productId ? { productId } : {});

        return failed(result) ? { available: false, products: [], modules: [] } : result.data;
    }

    // Each load is numbered, as the templates' below: a late answer never fills the rows of a later one.
    let gridLoads = 0;

    async function loadGridErrors(): Promise<void> {
        const load = ++gridLoads;
        const activity = await activityOf();

        if (load !== gridLoads)
            return;

        for (const row of grid.products) {
            const cell = byId('plProductRows').querySelector<HTMLElement>(`[data-pl-errors-of="${row.productId}"]`);
            const known = activity.products.find(p => p.productId === row.productId);

            if (cell && known)
                fillErrors(cell, known.errors, known.errorsUrl, row.productName);
            else if (cell && !activity.available && row.logsInUse)
                fillUnknown(cell);
        }
    }

    // The grid is read by the tab and, quietly, after a template is saved: an answer asked for before the one shown is dropped.
    let gridReads = 0;
    let gridShown = 0;

    async function readGrid(): Promise<ApiFail | null> {
        const read = ++gridReads;
        const result = await get<Grid>('Grid');

        if (failed(result))
            return result;

        if (read > gridShown) {
            gridShown = read;
            grid = result.data;
            renderGrid();
            renderTemplateChooser();
            dropStaleDraft();
            void loadGridErrors(); // the cells are new and empty
        }

        return null;
    }

    async function loadGrid(): Promise<void> {
        const failure = await readGrid();

        if (failure)
            report(failure);
    }

    function renderGrid(): void {
        const body = byId('plProductRows');
        clear(body);

        for (const row of grid.products) {
            const select = el('select', { className: 'form-select form-select-sm h28', attrs: { 'aria-label': `Template of ${row.productName}` } },
                row.templateNotMade && el('option', { text: NoTemplate, attrs: { value: '' } }),
                ...grid.templates.map(t => el('option', { text: t, attrs: { value: t } })));
            select.value = row.templateNotMade ? '' : row.template;
            select.addEventListener('change', () => void setTemplate(row, select.value));

            const open = el('a', { className: 'small12 me-3', text: 'Open logs', attrs: { target: '_blank', rel: 'noopener' } });
            const logs = setLogsAddress(open, row.logsUrl) ? open : null;

            const details = el('a', { className: 'small12', text: 'Details', attrs: { role: 'button', tabindex: '0' } });
            details.addEventListener('click', event => { event.preventDefault(); void openDetails(row.productId); });

            const edit = el('a', { className: 'btn btn-sm btn-outline-primary ms-2 py-0', text: row.templateNotMade ? 'Create template' : 'Edit template', attrs: { role: 'button', tabindex: '0' } });
            edit.addEventListener('click', event => { event.preventDefault(); void editTemplate(row.template, row.templateNotMade ? row.productId : undefined); });

            body.append(el('tr', { attrs: { 'data-pl-product': row.productName } },
                el('td', { text: row.productName }),
                el('td', {}, select),
                el('td', { className: `pl-tone-${row.tone}`, text: row.state }),
                el('td', { attrs: { 'data-pl-errors-of': row.productId } }),
                el('td', { className: 'text-end' }, logs, details, edit)));
        }
    }

    async function setTemplate(row: ProductRow, name: string): Promise<void> {
        const result = await post<ProductRow>('SetProductTemplate', { productId: row.productId }, { template: name });

        if (failed(result))
            report(result);

        await loadGrid();
    }


    // === Details ===

    const dialog = byId('plDetails');

    let detailsLoads = 0;

    function closeDetails(): void {
        detailsLoads++;
        hideKey();
        show(dialog, false);
    }

    // The product's log key: a credential, so it is on the page only while its product's Details show it.
    const keyButton = byId<HTMLButtonElement>('plDetailsKey');

    function hideKey(): void {
        keyButton.onclick = null;
        setText(byId('plKeyValue'), '');
        setText(byId('plKeyCopy'), 'Copy');
        show(byId('plKey'), false);
    }

    async function showKey(productId: string): Promise<void> {
        const load = detailsLoads;
        keyButton.disabled = true;
        const result = await post<{ id: string; name: string }>('LogKey', { productId });
        keyButton.disabled = false;

        if (load !== detailsLoads)
            return;

        // The page's error line is behind the dialog.
        if (failed(result)) {
            closeDetails();
            report(result);
            return error.scrollIntoView({ block: 'nearest' });
        }

        setText(byId('plKeyValue'), result.data.id);
        show(byId('plKey'), true);
        byId('plKey').scrollIntoView({ block: 'nearest' });
    }

    byId('plKeyCopy').addEventListener('click', () => {
        const value = byId('plKeyValue');

        // Without the clipboard (plain HTTP) or its permission the key is selected for a copy by hand.
        void (navigator.clipboard?.writeText(value.textContent ?? '') ?? Promise.reject()).then(() => setText(byId('plKeyCopy'), 'Copied'), () => {
            window.getSelection()?.selectAllChildren(value);
            setText(byId('plKeyCopy'), 'Press Ctrl+C');
        });
    });

    byId('plDetailsClose').addEventListener('click', closeDetails);
    dialog.addEventListener('click', event => { if (event.target === dialog) closeDetails(); });
    document.addEventListener('keydown', event => { if (event.key === 'Escape') closeDetails(); });

    function pathOf(path: string): HTMLElement {
        const at = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));

        return el('span', { className: 'path mono' }, el('span', { className: 'root', text: path.slice(0, at + 1) }), el('span', { className: 'mask', text: path.slice(at + 1) }));
    }

    async function loadModuleActivity(details: Details): Promise<void> {
        const load = ++detailsLoads;
        const activity = await activityOf(details.productId);

        if (load !== detailsLoads)
            return;

        for (const row of Array.from(byId('plDetailsRows').querySelectorAll<HTMLElement>('tr[data-pl-module]'))) {
            const [errors, last] = [row.querySelector<HTMLElement>('.pl-errors-cell'), row.querySelector<HTMLElement>('.pl-last-cell')];
            const known = activity.modules.find(m => m.module === row.getAttribute('data-pl-module'));

            if (!errors || !last)
                continue;

            if (!activity.available) {
                fillUnknown(errors);
                fillUnknown(last);
            } else if (row.hasAttribute('data-pl-elsewhere') && !known?.errors && !known?.lastLine) {
                fillUnknown(errors, Elsewhere);
                fillUnknown(last, Elsewhere);
            } else {
                fillErrors(errors, known?.errors ?? 0, known?.errorsUrl ?? null, known?.module ?? '');

                if (known && !known.lastLineKnown) {
                    fillUnknown(last);
                    continue;
                }

                clear(last);
                last.append(known?.lastLine
                    ? el('span', { text: ago(known.lastLine), attrs: { title: new Date(known.lastLine).toLocaleString() } })
                    : el('span', { className: 'muted', text: 'No lines', attrs: { title: 'The log store holds no line of this module' } }));
            }
        }
    }

    async function openDetails(productId: string): Promise<void> {
        const result = await get<Details>('Details', { productId });

        if (failed(result))
            return report(result);

        const details = result.data;
        setText(byId('plDetailsTitle'), details.productName);
        setText(byId('plDetailsTemplate'), details.templateNotMade ? NoTemplate : details.template);

        const rows = byId('plDetailsRows');
        clear(rows);

        for (const m of details.modules) {
            const folder = m.source === 'folder';
            const files = folder && m.files.length > 0
                ? el('div', { className: 'reads' }, ...m.files.flatMap(f => [el('span', { className: 'cat', text: f.name }), el('span', {}, pathOf(f.path))]))
                : null;

            rows.append(el('tr', { attrs: { 'data-pl-module': m.module, ...(m.storedElsewhere ? { 'data-pl-elsewhere': '' } : {}) } },
                el('td', { text: m.module }),
                el('td', {},
                    el('div', { className: 'd-flex align-items-center gap-2' },
                        el('span', { className: 'kind-tag', text: PlaceTags[m.source] ?? m.source }),
                        el('span', { className: m.source === 'system' ? 'muted' : 'mono', text: m.place ?? '' })),
                    files,
                    ...m.allow.map(a => el('div', { className: 'small12 mt-2', attrs: { 'data-pl-allow': a.host } },
                        el('div', { text: `To allow it, run this once on ${a.host}, ${a.where}:` }),
                        el('code', { className: 'user-select-all', text: a.command })))),
                el('td', { className: 'pl-errors-cell' }),
                el('td', { className: 'pl-last-cell' }),
                el('td', { className: `pl-tone-${m.tone}`, attrs: m.detail ? { title: m.detail } : {} },
                    el('div', { text: m.state }),
                    m.note ? el('div', { className: 'small12', text: m.note }) : null)));
        }

        if (details.modules.length === 0)
            rows.append(el('tr', {}, el('td', { className: 'muted', text: details.templateNotMade ? 'It has no template yet.' : 'Its template has no modules yet.', attrs: { colspan: '5' } })));

        setText(byId('plDetailsHosts'), 'Hosts: ' + (details.hosts.length === 0 ? 'none yet' : details.hosts.map(h => `${h.name} ${h.state}`).join(', ')));

        hideKey();
        keyButton.onclick = () => void showKey(details.productId);

        const edit = byId<HTMLAnchorElement>('plDetailsEdit');
        setText(edit, details.templateNotMade ? 'Create template' : `Edit ${details.template}`);
        edit.onclick = event => { event.preventDefault(); closeDetails(); void editTemplate(details.template, details.productId); };

        const logs = byId<HTMLAnchorElement>('plDetailsLogs');

        if (setLogsAddress(logs, details.logsUrl)) {
            logs.classList.remove('disabled');
            logs.removeAttribute('aria-disabled');
        } else {
            logs.classList.add('disabled');
            logs.setAttribute('aria-disabled', 'true');
        }

        show(dialog, true);
        void loadModuleActivity(details);
    }


    // === Templates ===

    const chooser = byId<HTMLSelectElement>('plTemplate');

    // The templates that are made, and the one open when it is not made yet: only while it is open.
    function renderTemplateChooser(current = chooser.value): void {
        const names = template && !grid.templates.includes(template.name) ? [...grid.templates, template.name] : grid.templates;
        clear(chooser);
        chooser.append(...names.map(t => el('option', { text: t, attrs: { value: t } })));
        chooser.value = names.includes(current) ? current : names[0] ?? '';
    }

    // A template opened to be created cannot be made any more once its product has another one: that one is shown instead.
    function dropStaleDraft(): void {
        const owner = template?.notMade ? grid.products.find(p => p.productId === template!.productId) : undefined;

        if (template?.notMade && !(owner?.templateNotMade && owner.template === template.name))
            void loadTemplate(owner?.template ?? grid.templates[0] ?? '', undefined, owner?.productId);
    }

    chooser.addEventListener('change', () => void loadTemplate(chooser.value));

    // productId: the product whose own template, not made yet, this is (two products may get the same name).
    async function editTemplate(name: string, productId?: string): Promise<void> {
        showTab(true);
        await loadTemplate(name, undefined, productId);
        window.scrollTo(0, 0);
    }

    // Each load is numbered: an answer that comes after a later load was asked for is not shown.
    let loads = 0;

    async function loadTemplate(name: string, keep?: { module: string; source: string | null }, productId?: string): Promise<void> {
        if (!name)
            return;

        const load = ++loads;
        const result = await get<Template>('Template', productId ? { name, productId } : { name });

        if (load !== loads)
            return;

        if (failed(result))
            return report(result);

        applyTemplate(result.data, keep);
    }

    function applyTemplate(next: Template, keep?: { module: string; source: string | null }): void {
        template = next;
        renderTemplateChooser(next.name);

        const module = keep ? template.modules.findIndex(m => m.name === keep.module) : -1;
        const source = module < 0 || !keep?.source ? 0 : Math.max(0, template.modules[module].sources.findIndex(s => s.name === keep.source));

        selection = module >= 0 ? { module, source } : template.modules.length > 0 ? { module: 0, source: 0 } : null;
        setText(byId('plUsedBy'), 'Used by: ' + (template.usedBy.length > 0 ? template.usedBy.join(', ') : 'no product'));
        renderTree();
        renderCard();
    }

    function renderTree(): void {
        const tree = byId('plTree');
        clear(tree);

        if (!template)
            return;

        template.modules.forEach((m, mi) => {
            const single = m.docker || m.systemLog;
            const add = single ? null : el('a', { className: 'tree-act', text: '+ source', attrs: { role: 'button', tabindex: '0' } });
            add?.addEventListener('click', event => { event.preventDefault(); event.stopPropagation(); select({ module: mi, source: -1 }); });

            const head = el('div', { className: `tree-mod${single ? ' tree-pick' : ''}${single && selection?.module === mi ? ' sel' : ''}`, attrs: { 'data-pl-tree-module': m.name } },
                el('span', { text: `\u{1F4C1} ${m.name}` }), add);

            if (single)
                head.addEventListener('click', () => select({ module: mi, source: 0 }));

            tree.append(head);

            if (!single)
                m.sources.forEach((s, si) => {
                    const row = el('div', { className: `tree-cat${selection?.module === mi && selection.source === si ? ' sel' : ''}`, attrs: { 'data-pl-tree-source': `${m.name}/${s.name}` } },
                        el('span', { text: s.name ?? '' }));
                    row.addEventListener('click', () => select({ module: mi, source: si }));
                    tree.append(row);
                });
        });
    }

    function select(next: Selection): void {
        selection = next;
        setError(null);
        renderTree();
        renderCard();
    }

    byId('plAddModule').addEventListener('click', event => { event.preventDefault(); select({ module: -1, source: -1 }); });

    // Deleting a module is rare: it is kept in a menu of the card, away from the list (owner, 2026-12-20).
    function moduleMenu(m: Module): HTMLElement {
        const remove = el('button', { className: 'dropdown-item small12', text: 'Delete module', attrs: { type: 'button' } });
        remove.addEventListener('click', () => void removeModule(m));

        return el('div', { className: 'dropdown' },
            el('button', { className: 'btn btn-sm pl-more', attrs: { type: 'button', 'data-bs-toggle': 'dropdown', 'aria-expanded': 'false', 'aria-label': `More actions of the module ${m.name}` } },
                el('i', { className: 'fa-solid fa-ellipsis' })),
            el('div', { className: 'dropdown-menu dropdown-menu-end' }, remove));
    }

    function renderCard(): void {
        const card = byId('plCard');
        clear(card);

        if (!template || !selection) {
            card.append(el('div', { className: 'muted', text: 'No modules yet.' }));
            return;
        }

        const isNew = selection.module < 0;
        const module: Module = isNew ? { name: '', docker: true, systemLog: false, place: '', sources: [] } : template.modules[selection.module];
        const source: Source = selection.source >= 0 && module.sources[selection.source]
            ? module.sources[selection.source]
            : { name: '', mask: '*.log', startPattern: null, vrl: null };
        const wrong: Record<string, HTMLElement> = {};

        function field(key: string, control: HTMLElement): HTMLElement[] {
            wrong[key] = el('div', { className: 'small12 text-danger mt-1 d-none', attrs: { 'data-pl-error': key } });
            return [control, wrong[key]];
        }

        const name = el('input', { className: 'form-control form-control-sm mono', attrs: { 'aria-label': 'Module name', placeholder: 'Module name', autocomplete: 'off' } });
        name.value = module.name;

        const kind = el('select', { className: 'form-select form-select-sm h28 pl-kind', attrs: { 'aria-label': 'Docker, Folder or System log' } },
            el('option', { text: 'Docker', attrs: { value: 'docker' } }), el('option', { text: 'Folder', attrs: { value: 'folder' } }),
            el('option', { text: 'System log', attrs: { value: 'system' } }));
        kind.value = module.docker ? 'docker' : module.systemLog ? 'system' : 'folder';

        const place = el('input', { className: 'form-control form-control-sm mono h28', attrs: { autocomplete: 'off', spellcheck: 'false' } });
        place.value = module.place ?? '';

        // A Folder module's folder is inside the one the module reports: shown, like a mask, after that folder.
        const placeRoot = el('span', { className: 'input-group-text prefix-chip', text: '<folder the module reports>/' });
        const placeGroup = el('div', { className: 'input-group input-group-sm flex-grow-1' }, placeRoot, place);

        const hint = el('div', { className: 'small12 muted mt-1' });

        const sourceName = el('input', { className: 'form-control form-control-sm mono', attrs: { 'aria-label': 'Name', autocomplete: 'off' } });
        sourceName.value = source.name ?? '';

        const mask = el('input', { className: 'form-control form-control-sm mono', attrs: { 'aria-label': 'Files to read', autocomplete: 'off', spellcheck: 'false' } });
        mask.value = source.mask ?? '';

        const start = el('input', { className: 'form-control form-control-sm mono mb-2', attrs: { 'aria-label': 'A record starts with', placeholder: '(each line is a record)', autocomplete: 'off', spellcheck: 'false' } });
        start.value = source.startPattern ?? '';

        const vrl = el('textarea', { className: 'form-control form-control-sm mono', attrs: { 'aria-label': 'Parsing script (VRL)', rows: '6', placeholder: '(no parsing: each line is stored as it is)', spellcheck: 'false' } });
        vrl.value = source.vrl ?? '';

        const fileFields = el('div', { className: 'row g-2 mb-2' },
            el('div', { className: 'col-5' },
                el('div', { className: 'muted mb-1', text: 'Name' }),
                ...field('sourceName', sourceName),
                el('div', { className: 'small12 muted mt-1', text: 'Stored with each line, to tell this module\'s files apart.' })),
            el('div', { className: 'col-7' },
                el('div', { className: 'muted mb-1', text: 'Files to read' }),
                el('div', { className: 'input-group input-group-sm' }, el('span', { className: 'input-group-text prefix-chip', text: '<module folder>/' }), mask),
                ...field('mask', el('span', {}))));

        const removeSource = el('a', { className: 'small12 text-danger', text: 'Remove the source', attrs: { role: 'button', tabindex: '0' } });
        const removeLine = el('div', { className: 'text-end mt-2' }, removeSource);
        removeSource.addEventListener('click', event => { event.preventDefault(); void save(true); });

        const title = el('div', { className: 'pl-card-title' });

        function describe(): void {
            const docker = kind.value === 'docker';
            const system = kind.value === 'system';
            const moduleName = name.value || 'new';
            place.setAttribute('aria-label', docker ? 'Container name' : 'Folder');
            place.setAttribute('placeholder', docker ? '' : '(the reported folder itself)');
            show(placeRoot, !docker);
            show(placeGroup, !system);
            show(parsingFields, !system);
            setText(hint, docker ? DockerHint : system ? SystemHint : FolderHint);
            show(fileFields, !docker && !system);
            show(removeLine, !docker && !system && !isNew && selection!.source >= 0 && module.sources.length > 0);
            setText(where, `Module ${moduleName}: where its logs are`);
            // A new module's name is typed in the title: it stays there, so typing keeps the focus.
            if (isNew) {
                if (title.firstChild !== name)
                    title.replaceChildren(name);
            } else {
                clear(title);
                title.append(el('span', { text: module.name }));

                if (!docker && !system)
                    title.append(el('span', { className: 'muted fw-normal', text: ' / ' }), el('span', { text: sourceName.value || 'new source' }));
            }
        }

        const where = el('div', { className: 'where-head' });
        kind.addEventListener('change', describe);
        name.addEventListener('input', describe);

        // The system log has nothing to fill in: its records, time and level are known.
        const parsingFields = el('div', {},
            el('div', { className: 'border-top my-3' }),
            el('div', { className: 'muted mb-1', text: 'A record starts with' }),
            ...field('startPattern', start),
            el('div', { className: 'muted mb-1', text: 'Parsing script (VRL)' }),
            ...field('vrl', vrl));

        const users = template.usedBy;
        const general = el('div', { className: 'small12 text-danger mt-2 d-none' });
        const saveButton = el('button', { className: 'btn btn-sm btn-primary', text: 'Save', attrs: { type: 'button' } });
        saveButton.addEventListener('click', () => void save(false));

        const copy = el('a', { className: 'copy-link', text: 'copy the template', attrs: { role: 'button', tabindex: '0' } });
        copy.addEventListener('click', event => { event.preventDefault(); showNameForm(true); });

        card.append(
            el('div', { className: 'd-flex justify-content-between align-items-baseline mb-2' }, title, isNew ? null : moduleMenu(module)),
            ...(isNew ? field('name', el('span', {})) : []),
            el('div', { className: 'mod-defaults' },
                where,
                el('div', { className: 'd-flex align-items-center gap-2' }, kind, placeGroup),
                ...field('place', el('span', {})),
                hint),
            fileFields,
            parsingFields,
            removeLine,
            general,
            el('div', { className: 'border-top mt-2 pt-2 d-flex align-items-center gap-2' },
                saveButton,
                el('span', { className: 'small12', text: users.length === 0 ? 'Changes no product' : `Changes ${users.length} ${users.length === 1 ? 'product' : 'products'}: ${users.join(', ')}` }),
                el('div', { className: 'flex-grow-1' }),
                el('span', { className: 'small12 muted' }, 'To change it for one product only, ', copy, '.')));

        describe();

        async function save(removing: boolean): Promise<void> {
            const docker = kind.value === 'docker';
            const systemLog = kind.value === 'system';
            const edited: Source = { oldName: selection!.source >= 0 && !isNew ? source.name : null, name: sourceName.value.trim(), mask: mask.value.trim(), startPattern: start.value, vrl: vrl.value };
            let sources: Source[];

            if (systemLog)
                sources = [];
            else if (docker)
                sources = [{ ...edited, name: null, mask: null }];
            else if (module.docker || module.systemLog || isNew)
                sources = [edited];
            else {
                sources = module.sources.map(s => ({ ...s, oldName: s.name }));

                if (removing)
                    sources.splice(selection!.source, 1);
                else if (selection!.source >= 0)
                    sources[selection!.source] = edited;
                else
                    sources.push(edited);
            }

            // Another place drops what the module read until now: said before, as a removal is.
            const lost = isNew || !systemLog ? null
                : module.docker ? (module.sources.some(s => s.startPattern || s.vrl) ? 'its parsing' : null)
                : module.sources.length > 0 ? `its ${module.sources.length === 1 ? 'source' : 'sources'} ${module.sources.map(s => s.name).join(', ')}` : null;

            if (lost && !window.confirm(`Read the system log instead? The module ${module.name} loses ${lost}.`))
                return;

            if (removing && !window.confirm(`Remove the source ${source.name} of the module ${module.name}?`))
                return;

            const written: Module = { name: (isNew ? name.value : module.name).trim(), docker, systemLog, place: systemLog ? '' : place.value.trim(), sources };
            saveButton.disabled = true;
            const result = await post<Template>('SaveTemplateModule', { name: template!.name },
                { oldName: isNew ? null : module.name, module: written, expectedRevision: template!.notMade ? null : template!.revision, productId: template!.notMade ? template!.productId : null });
            saveButton.disabled = false;

            if (failed(result))
                return showWrong(result);

            await refreshGridQuietly();
            ++loads; // a load asked for before this write is not shown over it
            applyTemplate(result.data, { module: written.name, source: docker || systemLog || removing ? null : edited.name });
        }

        function showWrong(result: ApiFail): void {
            for (const node of Object.values(wrong))
                show(node, false);

            let placed = false;

            for (const [key, messages] of Object.entries(result.details ?? {})) {
                const node = wrong[key];

                if (node) {
                    setText(node, messages.join(' '));
                    show(node, true);
                    placed = true;
                }
            }

            const rest = Object.entries(result.details ?? {}).filter(([key]) => !wrong[key]).flatMap(([, m]) => m);
            setText(general, [...(placed ? [] : [result.message]), ...rest].filter(m => !!m).join(' '));
            show(general, !!general.textContent);
        }
    }

    async function removeModule(m: Module): Promise<void> {
        if (!template || !window.confirm(`Remove the module ${m.name} from ${template.name}? It changes ${template.usedBy.length} product(s).`))
            return;

        const result = await post<Template>('RemoveTemplateModule', { name: template.name }, { module: m.name, expectedRevision: template.revision });

        if (failed(result))
            return report(result);

        ++loads; // a load asked for before this write is not shown over it
        applyTemplate(result.data);
    }

    async function refreshGridQuietly(): Promise<void> {
        await readGrid();
    }


    // === Copy template, + New template ===

    let copying = false;

    function showNameForm(copy: boolean): void {
        copying = copy;
        byId('plNameWhat').replaceChildren(...(copy ? ['Copy ', el('b', { text: template?.name ?? '' }), ' as'] : ['New template']));
        byId<HTMLInputElement>('plNameInput').value = '';
        setText(byId('plNameOk'), copy ? 'Copy' : 'Create');
        setText(byId('plNameNote'), copy ? 'The copy is used by no product until you switch one to it.' : 'Empty, used by no product until you switch one to it.');
        show(byId('plNameError'), false);
        show(byId('plNameForm'), true);
        byId<HTMLInputElement>('plNameInput').focus();
    }

    byId('plCopy').addEventListener('click', event => { event.preventDefault(); showNameForm(true); });
    byId('plNew').addEventListener('click', event => { event.preventDefault(); showNameForm(false); });
    byId('plNameCancel').addEventListener('click', event => { event.preventDefault(); show(byId('plNameForm'), false); });

    async function createTemplate(): Promise<void> {
        const own = byId<HTMLInputElement>('plNameInput').value.trim();
        const result: ApiResult<Template> = await post<Template>('CreateTemplate', {}, { name: own + Suffix, copyOf: copying ? template?.name : null });

        if (failed(result)) {
            setText(byId('plNameError'), Object.values(result.details ?? {}).flat().join(' ') || result.message);
            show(byId('plNameError'), true);
            return;
        }

        show(byId('plNameForm'), false);
        await refreshGridQuietly();
        ++loads; // a load asked for before this write is not shown over it
        applyTemplate(result.data);
    }

    byId('plNameOk').addEventListener('click', () => void createTemplate());
    byId('plNameInput').addEventListener('keydown', event => { if (event.key === 'Enter') void createTemplate(); });


    // === Start ===

    void (async () => {
        await loadGrid();

        if (data.tab === 'types' && data.typeName)
            await editTemplate(data.typeName);
        else
            await loadTemplate(chooser.value);
    })();
}
