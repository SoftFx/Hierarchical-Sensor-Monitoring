// The Products tab of the product logs page (#2043): pick a root product, then its product type, the tenant of its
// folder, its log names, its own sources and the sources of its type it switches off, what its hosts read, and what its
// hosts report. The sources are one whole-list write with the revisions they were read at; a 409 keeps the draft.

import * as api from './api';
import { ApiFail, FolderTenant, LogSource, PageData, ProductHosts, ProductListItem, ProductLogs, ProductType } from './api';
import { append, button, byId, cell, clear, el, noteRow, setText, show, time } from './dom';
import { clearErrors, reportFailure, showBanner, unreadableText } from './errors';

type FieldType = 'text' | 'list' | 'int' | 'bool';
type FieldDef = [field: string, label: string, type: FieldType];

const SourceKinds = ['folder', 'windowsEventLog', 'journal', 'containers'];

// The conventional sources a product reads without listing them; a listed entry with the id changes or switches one off.
const ConventionSources = new Map<string, string>([
    ['convention:root', 'folder'],
    ['convention:containers', 'containers'],
]);

const CommonFields: FieldDef[] = [
    ['application', 'Application', 'text'],
    ['log', 'Log', 'text'],
];

// The kind-specific members of a source (LogSourceDto); the others stay null for the kind.
const KindFields: Record<string, FieldDef[]> = {
    folder: [
        ['path', 'Path', 'text'],
        ['include', 'File masks, one per line', 'list'],
        ['exclude', 'Exclusions, one per line', 'list'],
        ['fingerprintLines', 'Fingerprint lines', 'int'],
        ['skipHeaderLines', 'Skip header lines', 'int'],
        ['deleteUploaded', 'Delete uploaded files', 'bool'],
    ],
    windowsEventLog: [
        ['channels', 'Channels, one per line', 'list'],
        ['eventFilter', 'Event filter', 'text'],
    ],
    journal: [
        ['units', 'Units, one per line', 'list'],
    ],
    containers: [
        ['includeNames', 'Container names, one per line', 'list'],
        ['excludeNames', 'Excluded names, one per line', 'list'],
        ['includeImages', 'Images, one per line', 'list'],
        ['excludeImages', 'Excluded images, one per line', 'list'],
        ['includeLabels', 'Labels, one per line', 'list'],
        ['excludeLabels', 'Excluded labels, one per line', 'list'],
    ],
};


interface State {
    products: ProductListItem[];
    types: string[];
    selected: string | null;
    product: ProductLogs | null;
    productType: ProductType | null;

    // The sources draft and the revisions it was read at; kept over a 409 until the administrator reloads.
    draft: LogSource[];
    disabled: Set<string>;
    baseRevision: number;
    baseTypeRevision: number | null;
    dirty: boolean;
}

export interface ProductsTab {
    readonly products: () => ProductListItem[];
    select(productId: string): void;
    refreshList(): Promise<void>;
    onListChanged(listener: () => void): void;
}


export function initProducts(data: PageData, globalBanner: HTMLElement, onSelect: (productId: string | null) => void): ProductsTab {
    const state: State = {
        products: data.products ?? [],
        types: data.productTypes ?? [],
        selected: null,
        product: null,
        productType: null,
        draft: [],
        disabled: new Set<string>(),
        baseRevision: 0,
        baseTypeRevision: null,
        dirty: false,
    };

    const listeners: (() => void)[] = [];
    let checkCounter = 0;

    // The selection generation: every pick of a product advances it, and every async step of the page captures it before
    // it awaits and drops its answer when it changed meanwhile. Without it a slow answer for the product picked before
    // (its type, its hosts, a write's answer) would land on the page of the one picked after, and a save would go to the
    // wrong product. The list of products has its own, so an older listing never replaces a newer one.
    let selection = 0;
    let listing = 0;

    const select = byId<HTMLSelectElement>('plProductSelect');
    const filter = byId<HTMLInputElement>('plProductFilter');
    const typeCard = byId('plTypeCard');
    const namesCard = byId('plNamesCard');
    const sourcesCard = byId('plSourcesCard');
    const summary = byId('plProductSummary');


    // === The picker ===

    function optionText(product: ProductListItem): string {
        const parts = [product.productName, product.folderName ?? 'no folder', product.productType ?? 'no type'];

        if (product.logsInUse)
            parts.push('logs in use');

        if (product.unreadable)
            parts.push('row unreadable');

        return parts.join(' · ');
    }

    function renderPicker(): void {
        const term = filter.value.trim().toLowerCase();

        clear(select);

        for (const product of state.products) {
            const option = el('option', { text: optionText(product), attrs: { value: product.productId } });

            option.hidden = term.length > 0 && !optionText(product).toLowerCase().includes(term);
            option.selected = product.productId === state.selected;
            select.appendChild(option);
        }

        show(byId('plNoProducts'), state.products.length === 0);
    }

    async function refreshList(): Promise<void> {
        const token = ++listing;
        const result = await api.get<ProductListItem[]>('Products');

        if (token !== listing)
            return;

        if (api.failed(result))
            return failGlobal(result);

        state.products = result.data;
        renderPicker();
        listeners.forEach(listener => listener());
    }

    filter.addEventListener('input', renderPicker);

    select.addEventListener('change', () => {
        const id = select.value;

        if (id === state.selected)
            return;

        if (state.dirty && !window.confirm('The sources have unsaved changes. Drop them?')) {
            select.value = state.selected ?? '';
            return;
        }

        void selectProduct(id);
    });


    // === A product ===

    // Until the new product is read, nothing of the one before stays on the page to be saved.
    async function selectProduct(productId: string): Promise<void> {
        selection++;
        state.selected = productId;
        state.product = null;
        state.productType = null;
        state.draft = [];
        setDirty(false);
        renderPicker();
        render();
        onSelect(productId);
        await loadProduct(false);
    }

    // keepDraft: the sources draft survives (a write of the names, which do not touch the sources).
    async function loadProduct(keepDraft: boolean): Promise<void> {
        const id = state.selected;
        const token = selection;

        if (!id)
            return;

        const result = await api.get<ProductLogs>('Product', { productId: id });

        if (token !== selection)
            return;

        if (api.failed(result)) {
            show(byId('plProduct'), false);
            show(byId('plProductEmpty'), true);
            return failGlobal(result);
        }

        if (!await setProduct(result.data, token, keepDraft))
            return;

        void loadTenant();
        void loadHosts();
    }

    // keepDraft: a dirty sources draft survives. ownWrite: the product is the answer of this page's own write of the
    // names, so the draft's base revision follows it when that write was the only change since (one revision on).
    // token: the selection the product was read under. Nothing is changed before the last await, so an answer that
    // comes back after another product was picked changes nothing. False when it was dropped.
    async function setProduct(product: ProductLogs, token: number, keepDraft: boolean, ownWrite = false): Promise<boolean> {
        let productType: ProductType | null = null;

        if (product.productType) {
            const type = await api.get<ProductType>('ProductType', { name: product.productType });

            if (token !== selection)
                return false;

            if (!api.failed(type))
                productType = type.data;
            else
                failGlobal(type);
        }

        if (token !== selection || product.productId !== state.selected)
            return false;

        // Two answers for the same product (a write's and a read's) can come back in either order: the older one is dropped.
        if (state.product?.productId === product.productId && product.revision < state.product.revision)
            return false;

        state.product = product;
        state.productType = productType;

        if (!keepDraft || !state.dirty) {
            state.draft = (product.sources ?? []).map(source => ({ ...source }));
            state.disabled = new Set(product.disabledTypeSourceIds ?? []);
            state.baseRevision = product.revision;
            state.baseTypeRevision = product.productTypeRevision ?? null;
            setDirty(false);
            show(byId('plSourcesConflict'), false);
        }
        else if (ownWrite && product.revision === state.baseRevision + 1) {
            // A names write advances the product's revision without touching its sources. Any other change keeps the old
            // base, so the draft's save answers 409 rather than overwrite what someone else saved.
            state.baseRevision = product.revision;
        }

        render();
        return true;
    }

    function render(): void {
        const product = state.product;

        show(byId('plProductEmpty'), !product);
        show(byId('plProduct'), !!product);

        if (!product)
            return;

        const listed = state.products.find(p => p.productId === product.productId);

        setText(byId('plProductName'), product.productName);
        setText(byId('plProductFolder'), listed?.folderName ?? 'none');
        setText(byId('plProductRevision'), String(product.revision));
        showBanner(byId('plProductBanner'), unreadableText(product.unreadableRows));

        renderType();
        renderNames();
        renderSources();
        renderEffective();
    }


    // === Product type ===

    function renderType(): void {
        const typeSelect = byId<HTMLSelectElement>('plProductType');
        const current = state.product?.productType ?? '';

        clear(typeSelect);
        typeSelect.appendChild(el('option', { text: '(no type)', attrs: { value: '' } }));

        const names = [...state.types];

        if (current && !names.includes(current))
            names.push(current);

        for (const name of names) {
            const option = el('option', { text: name, attrs: { value: name } });
            option.selected = name === current;
            typeSelect.appendChild(option);
        }
    }

    byId('plProductTypeSave').addEventListener('click', async () => {
        if (!state.product)
            return;

        if (state.dirty && !window.confirm('Setting the type drops the unsaved changes of the sources. Go on?'))
            return;

        const value = byId<HTMLSelectElement>('plProductType').value;
        const token = selection;
        const result = await api.post<ProductLogs>('SetProductType', { productId: state.product.productId }, { productType: value || null });

        void refreshList();

        if (token !== selection)
            return;

        if (api.failed(result))
            return reportFailure(typeCard, result, summary);

        clearErrors(typeCard, summary);
        state.dirty = false;

        if (await setProduct(result.data, token, false))
            void loadHosts();
    });


    // === Folder tenant ===

    async function loadTenant(): Promise<void> {
        const input = byId<HTMLInputElement>('plFolderTenant');
        const note = byId('plFolderTenantNote');
        const saveButton = byId<HTMLButtonElement>('plFolderTenantSave');
        const folderId = state.products.find(p => p.productId === state.selected)?.folderId ?? null;

        input.value = '';

        if (!folderId) {
            input.disabled = true;
            saveButton.disabled = true;
            setText(note, `The product is in no folder: its lines go to ${state.product?.tenant ?? 'the default tenant'}.`);
            return;
        }

        input.disabled = false;
        saveButton.disabled = false;

        const token = selection;
        const result = await api.get<FolderTenant>('FolderTenant', { folderId });

        if (token !== selection)
            return;

        if (api.failed(result)) {
            setText(note, result.message);
            return;
        }

        const tenant = result.data;

        input.value = tenant.isDefault ? '' : tenant.tenant ?? '';
        setText(note, unreadableText(tenant.unreadableRows)
            ?? (tenant.isDefault ? `The folder has no tenant of its own: the default ${tenant.tenant ?? ''}.` : 'Every product of the folder writes to this tenant.'));
    }

    byId('plFolderTenantSave').addEventListener('click', async () => {
        const folderId = state.products.find(p => p.productId === state.selected)?.folderId;

        if (!folderId)
            return;

        const tenant = byId<HTMLInputElement>('plFolderTenant').value.trim();
        const token = selection;
        const result = await api.post<FolderTenant>('SetFolderTenant', { folderId }, { tenant: tenant || null });

        if (token !== selection)
            return;

        if (api.failed(result))
            return reportFailure(typeCard, result, summary);

        clearErrors(typeCard, summary);
        await loadProduct(true);
    });


    // === Log names ===

    function renderNames(): void {
        const body = byId('plNames');
        const product = state.product;

        clear(body);

        if (!product)
            return;

        for (const name of product.names ?? []) {
            const row = el('tr', {},
                cell(name.name, 'text-break'),
                cell(name.tenant ?? `folder's (${product.tenant ?? 'default'})`),
                cell(name.origin),
                cell([time(name.addedAt), name.addedBy].filter(Boolean).join(' by ')));

            const actions = el('td', { className: 'text-end' });

            if (name.origin !== 'ownName')
                actions.appendChild(button('Remove', 'btn btn-sm btn-outline-danger', () => void removeName(name.name, name.tenant),
                    'Remove the name: its lines stay in the store, readable by administrators'));

            row.appendChild(actions);
            body.appendChild(row);
        }
    }

    async function removeName(name: string, tenant: string | null): Promise<void> {
        if (!state.product || !window.confirm(`Remove the log name '${name}' from the product?`))
            return;

        const token = selection;
        const result = await api.post<ProductLogs>('RemoveLogName', { productId: state.product.productId }, { name, tenant });

        void refreshList();

        if (token !== selection)
            return;

        if (api.failed(result))
            return reportFailure(namesCard, result, summary);

        clearErrors(namesCard, summary);
        await setProduct(result.data, token, true, true);
    }

    byId('plAddName').addEventListener('click', async () => {
        if (!state.product)
            return;

        const nameInput = byId<HTMLInputElement>('plNewName');
        const tenantInput = byId<HTMLInputElement>('plNewNameTenant');
        const token = selection;
        const result = await api.post<ProductLogs>('AddLogName', { productId: state.product.productId },
            { name: nameInput.value.trim(), tenant: tenantInput.value.trim() || null });

        void refreshList();

        if (token !== selection)
            return;

        if (api.failed(result))
            return reportFailure(namesCard, result, summary);

        clearErrors(namesCard, summary);
        nameInput.value = '';
        tenantInput.value = '';
        await setProduct(result.data, token, true, true);
    });


    // === Own sources and the type's sources ===

    function setDirty(dirty: boolean): void {
        state.dirty = dirty;
        show(byId('plSourcesDirty'), dirty);
    }

    function renderSources(): void {
        const list = byId('plSources');

        clear(list);

        if (state.draft.length === 0)
            list.appendChild(el('p', { className: 'text-muted small', text: 'No own sources.' }));

        state.draft.forEach((source, index) => list.appendChild(sourceEditor(source, index)));

        renderTypeSources();
    }

    function sourceEditor(source: LogSource, index: number): HTMLElement {
        const key = `sources[${index}]`;
        const card = el('div', { className: 'border rounded p-2 mb-2', attrs: { 'data-error-key': key } });

        const kind = el('select', { className: 'form-select form-select-sm w-auto', attrs: { 'data-error-key': `${key}.kind`, 'aria-label': 'Kind' } });

        for (const name of SourceKinds) {
            const option = el('option', { text: name, attrs: { value: name } });
            option.selected = name === source.kind;
            kind.appendChild(option);
        }

        // A conventional source keeps its kind, and the conventional root has no path: the agent knows it.
        const convention = !!source.id && ConventionSources.has(source.id);
        kind.disabled = convention;

        kind.addEventListener('change', () => {
            for (const [field] of KindFields[source.kind] ?? [])
                source[field] = null;

            source.kind = kind.value;
            source.deleteUploaded = null;
            setDirty(true);
            renderSources();
        });

        const enabled = el('input', { className: 'form-check-input', attrs: { type: 'checkbox', id: `plSourceEnabled${index}` } });
        enabled.checked = source.enabled !== false;
        enabled.addEventListener('change', () => {
            source.enabled = enabled.checked;
            setDirty(true);
        });

        const header = el('div', { className: 'd-flex align-items-center gap-2 mb-2' },
            kind,
            el('span', { className: 'small text-muted text-break', text: source.id ? `id ${source.id}` : 'new source' }),
            el('div', { className: 'form-check ms-auto mb-0' },
                enabled,
                el('label', { className: 'form-check-label small', text: 'Enabled', attrs: { for: `plSourceEnabled${index}` } })),
            button('Remove', 'btn btn-sm btn-outline-danger', () => {
                state.draft.splice(index, 1);
                setDirty(true);
                renderSources();
            }));

        const grid = el('div', { className: 'row g-2' });

        for (const def of [...CommonFields, ...(KindFields[source.kind] ?? [])]) {
            if (convention && def[0] === 'path')
                continue;

            grid.appendChild(fieldEditor(source, def, `${key}.${def[0]}`, index));
        }

        append(card, header, grid);

        return card;
    }

    function fieldEditor(source: LogSource, [field, label, type]: FieldDef, errorKey: string, index: number): HTMLElement {
        const id = `plSource${index}_${field}`;
        const column = el('div', { className: type === 'list' ? 'col-md-6' : 'col-md-4' });
        const value = source[field];

        if (type === 'bool') {
            const input = el('input', { className: 'form-check-input', attrs: { type: 'checkbox', id, 'data-error-key': errorKey } });
            input.checked = value === true;
            input.addEventListener('change', () => {
                source[field] = input.checked;
                setDirty(true);
            });

            column.appendChild(el('div', { className: 'form-check mt-4' }, input, el('label', { className: 'form-check-label small', text: label, attrs: { for: id } })));
            return column;
        }

        column.appendChild(el('label', { className: 'form-label small mb-0', text: label, attrs: { for: id } }));

        if (type === 'list') {
            const area = el('textarea', { className: 'form-control form-control-sm', attrs: { id, rows: '2', 'data-error-key': errorKey } });
            area.value = Array.isArray(value) ? value.map(v => String(v)).join('\n') : '';
            area.addEventListener('input', () => {
                const lines = area.value.split('\n').map(line => line.trim()).filter(line => line.length > 0);
                source[field] = lines.length > 0 ? lines : null;
                setDirty(true);
            });

            column.appendChild(area);
            return column;
        }

        const input = el('input', { className: 'form-control form-control-sm', attrs: { id, type: type === 'int' ? 'number' : 'text', 'data-error-key': errorKey, autocomplete: 'off' } });
        input.value = value === null || value === undefined ? '' : String(value);
        input.addEventListener('input', () => {
            const text = input.value.trim();

            source[field] = text === '' ? null : type === 'int' ? Number.parseInt(text, 10) : input.value;
            setDirty(true);
        });

        column.appendChild(input);
        return column;
    }

    function renderTypeSources(): void {
        const box = byId('plTypeSources');
        const type = state.productType;

        clear(box);

        if (!state.product?.productType) {
            box.appendChild(el('p', { className: 'text-muted small mb-0', text: 'The product has no type.' }));
            return;
        }

        const ids = new Set<string>();

        for (const source of type?.sources ?? []) {
            const id = source.id ?? '';
            ids.add(id);
            box.appendChild(typeSourceCheck(id, `${source.kind}: ${describe(source)}`));
        }

        // Ids switched off before a change of the type took the source away: kept until unchecked here.
        for (const id of state.disabled) {
            if (!ids.has(id))
                box.appendChild(typeSourceCheck(id, 'no longer a source of the type'));
        }

        if (box.childElementCount === 0)
            box.appendChild(el('p', { className: 'text-muted small mb-0', text: 'The type has no sources.' }));
    }

    function typeSourceCheck(id: string, text: string): HTMLElement {
        const inputId = `plTypeSource_${checkCounter++}`;
        const input = el('input', { className: 'form-check-input', attrs: { type: 'checkbox', id: inputId, 'data-error-key': 'disabledTypeSourceIds' } });
        input.checked = !state.disabled.has(id);
        input.addEventListener('change', () => {
            if (input.checked)
                state.disabled.delete(id);
            else
                state.disabled.add(id);

            setDirty(true);
        });

        return el('div', { className: 'form-check' },
            input,
            el('label', { className: 'form-check-label small text-break', attrs: { for: inputId } },
                el('code', { text: id }), ' ', text));
    }

    byId('plSourcesSave').addEventListener('click', async () => {
        if (!state.product)
            return;

        const sources = state.draft.map(source => {
            const copy: LogSource = { ...source };
            delete copy.origin;
            return copy;
        });

        const token = selection;
        const result = await api.post<ProductLogs>('SetProductSources', { productId: state.product.productId }, {
            sources,
            disabledTypeSourceIds: [...state.disabled],
            expectedRevision: state.baseRevision,
            expectedTypeRevision: state.baseTypeRevision,
        });

        if (token !== selection) {
            void refreshList();
            return;
        }

        if (api.failed(result)) {
            if (result.status === 409) {
                clearErrors(sourcesCard, summary);
                setText(byId('plSourcesConflictText'), `Changed by someone else: ${result.message} Your draft is kept below.`);
                show(byId('plSourcesConflict'), true);
                return;
            }

            return reportFailure(sourcesCard, result, summary);
        }

        clearErrors(sourcesCard, summary);
        state.dirty = false;
        void refreshList();

        if (await setProduct(result.data, token, false))
            void loadHosts();
    });

    byId('plSourcesReload').addEventListener('click', async () => {
        state.dirty = false;
        clearErrors(sourcesCard, summary);
        await loadProduct(false);
    });

    byId('plAddSource').addEventListener('click', () => {
        const value = byId<HTMLSelectElement>('plNewSourceKind').value;

        // A conventional source is listed once, switched off: that is what listing it is for most of the time.
        if (ConventionSources.has(value)) {
            if (!state.draft.some(source => source.id === value))
                state.draft.push({ id: value, kind: ConventionSources.get(value), enabled: false });
        }
        else
            state.draft.push({ kind: value, enabled: true });

        setDirty(true);
        renderSources();
    });


    // === What the hosts read and report ===

    function renderEffective(): void {
        const body = byId('plEffective');

        clear(body);

        for (const effective of state.product?.effectiveSources ?? []) {
            const source = effective.source;

            body.appendChild(el('tr', {},
                cell(source.id ?? '', 'text-break'),
                cell(source.kind),
                cell([source.application, source.log].filter(Boolean).join(' / ')),
                cell(describe(source), 'text-break'),
                cell(effective.implicit ? 'convention' : effective.fromProductType ? `type ${state.product?.productType ?? ''}` : 'own'),
                cell(source.enabled === false ? 'no' : 'yes')));
        }

        if (body.childElementCount === 0)
            body.appendChild(noteRow('Nothing.', 6));
    }

    async function loadHosts(): Promise<void> {
        const id = state.selected;
        const token = selection;
        const body = byId('plHosts');
        const banner = byId('plHostsBanner');

        if (!id)
            return;

        const result = await api.get<ProductHosts>('Hosts', { productId: id });

        if (token !== selection)
            return;

        const platforms = byId('plHostPlatforms');

        clear(body);
        clear(platforms);

        if (api.failed(result)) {
            showBanner(banner, result.message);
            return;
        }

        showBanner(banner, null);

        const hosts = result.data;

        // One configuration per platform: its state (with the reason when it is not composed), version and files.
        for (const platform of hosts.platforms ?? []) {
            const skipped = el('td', { className: 'small' });

            for (const source of platform.sources.filter(s => s.skipped))
                skipped.appendChild(el('div', { className: 'text-break', text: `${source.sourceId}: ${source.skipped}` }));

            platforms.appendChild(el('tr', {},
                cell(platform.platform),
                cell(platform.reason ? `${platform.state}: ${platform.reason}` : platform.state, 'text-break'),
                cell(platform.version ?? ''),
                cell(platform.files.map(f => `${f.name} (${f.version})`).join(', '), 'small text-break'),
                skipped));
        }

        if (platforms.childElementCount === 0)
            platforms.appendChild(noteRow('No platform.', 5));

        for (const host of hosts.hosts) {
            const sources = el('td', { className: 'small' });

            for (const source of host.sources)
                sources.appendChild(el('div', { className: 'text-break', text: [source.sourceId ?? source.componentId, source.state, source.detail].filter(Boolean).join(': ') }));

            body.appendChild(el('tr', {},
                cell(host.host, 'text-break'),
                cell(host.platform ?? 'unknown'),
                cell([host.version, host.current ? 'current' : 'not current'].filter(Boolean).join(', ')),
                cell(host.applied ? 'yes' : 'no'),
                cell(host.problem ?? '', 'text-break'),
                sources,
                cell(time(host.at))));
        }

        if (hosts.hosts.length === 0)
            body.appendChild(noteRow('No host has reported yet.', 7));
    }


    // === Shared ===

    function failGlobal(failure: ApiFail): void {
        showBanner(globalBanner, failure.message);
    }

    renderPicker();

    if (data.productId)
        void selectProduct(data.productId);

    return {
        products: () => state.products,
        select: (productId: string) => {
            if (state.dirty && productId !== state.selected && !window.confirm('The sources have unsaved changes. Drop them?'))
                return;

            void selectProduct(productId);
        },
        refreshList,
        onListChanged: listener => listeners.push(listener),
    };
}


// What a source reads, in one line of text.
export function describe(source: LogSource): string {
    const list = (field: string) => Array.isArray(source[field]) ? (source[field] as unknown[]).map(v => String(v)).join(', ') : '';

    switch (source.kind) {
        case 'folder':
            return [source.path ?? (source.id === 'convention:root' ? 'the conventional root' : ''), list('include')].filter(Boolean).join(' ');
        case 'windowsEventLog':
            return list('channels');
        case 'journal':
            return list('units');
        case 'containers':
            return list('includeNames') || 'all containers';
        default:
            return '';
    }
}
