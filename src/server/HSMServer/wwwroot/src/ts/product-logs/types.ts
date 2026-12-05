// The Product types tab of the product logs page (#2043, step 8.4): pick, create, describe or delete a product type, then
// edit its sections: rules (parsing rules, class routes and the default class, what is not kept), sources, masking (its own,
// saved with the rules, and the masking of all types, a write of its own), sensors from logs and saved queries.
//
// Every section is a whole-list draft kept with the revision it was read at and sent back as expectedRevision: a 409 shows
// "Changed by someone else" and keeps the draft until the administrator reloads; a 422 marks the fields its keys name. The
// type's rules, sources and description share the type's revision, so a write of one moves the base of another dirty draft
// on only when its answer is exactly one revision later (only this page's own change happened). Picking a type advances a
// selection generation: every answer captured under an older one is dropped. Everything shown is text.

import * as api from './api';
import { ClassRoute, HostRules, LogSource, LogStore, MaskingRule, MaskingRules, PageData, ParsingRule, ProductQueryLinks, ProductType, RulesPreview,
    SavedQuery, SensorDefinition, TypeQueries, TypeSensors } from './api';
import { byId, clear, el, setEnabled, setText, show, whileSaving } from './dom';
import { clearErrors, reportFailure, Scope, showBanner, showSummary, unreadableText } from './errors';
import { hasLocalErrors, linesOf } from './fields';
import { ListOptions } from './lists';
import { newMaskingRule, renderMaskingList } from './masking';
import { MaxPreviewLines, pastedLines, renderPreview } from './preview';
import { ProductsTab } from './products';
import { ClassChoices, classField, newRule, renderDrops, renderParsingRules, renderRoutes, structuredCovers } from './rules';
import { newQuery, newSensor, queriesForWrite, renderQueries, renderQueryLinks, renderSensors, sensorsForWrite } from './sensors';
import { newSource, renderSourceList, sourcesForWrite } from './sources';

export const Sections = ['rules', 'sources', 'masking', 'sensors', 'queries'];

export interface TypesTab {
    // The tab opened: the first time it reads the store, the masking of all types and the types (and opens the linked type).
    load(): Promise<void>;
    current(): { type: string | null; section: string };
}

interface RulesItems {
    parsingRules: ParsingRule[];
    maskingRules: MaskingRule[];
    classRoutes: ClassRoute[];
    defaultClass: string | null;
}

// A whole-list draft: the items, the revision they were read at, and whether they changed since.
class Draft<T> {
    items: T;
    base = 0;
    dirty = false;

    constructor(empty: T, private readonly markers: () => HTMLElement[]) {
        this.items = empty;
    }

    setDirty(dirty: boolean): void {
        this.dirty = dirty;
        this.markers().forEach(marker => show(marker, dirty));
    }

    reset(items: T, base: number): void {
        this.items = copy(items);
        this.base = base;
        this.setDirty(false);
    }
}

function copy<T>(value: T): T {
    return value === undefined ? value : JSON.parse(JSON.stringify(value)) as T;
}


export function initTypes(data: PageData, products: ProductsTab, onChange: () => void): TypesTab {
    const state = {
        loaded: false,
        types: [] as ProductType[],
        selected: null as string | null,
        type: null as ProductType | null,
        store: null as LogStore | null,
        section: Sections.includes(data.section ?? '') ? data.section : Sections[0],
        // The parsing rules are edited as JSON (the fallback for what the structured editor does not show).
        raw: false,
    };

    // The selection generation (see the Products tab): advanced by every pick of a type; the type list has its own.
    let selection = 0;
    let listing = 0;

    const rules = new Draft<RulesItems>({ parsingRules: [], maskingRules: [], classRoutes: [], defaultClass: null },
        () => [byId('plRulesDirtyNote'), ...Array.from(document.querySelectorAll<HTMLElement>('[data-pl-rules-dirty]'))]);
    const sources = new Draft<LogSource[]>([], () => [byId('plTypeSourcesDirty')]);
    const globalMasking = new Draft<MaskingRule[]>([], () => [byId('plGlobalMaskingDirty')]);
    const sensors = new Draft<SensorDefinition[]>([], () => [byId('plSensorsDirty')]);
    const queries = new Draft<SavedQuery[]>([], () => [byId('plQueriesDirty')]);

    const picker = byId<HTMLSelectElement>('plTypeSelect');
    const typeSummary = byId('plTypeSummary');
    const rulesPane = byId('plSectionRules');
    const typeMaskingCard = byId('plTypeMaskingCard');
    const rulesScope: Scope = [rulesPane, typeMaskingCard];
    const rawText = byId<HTMLTextAreaElement>('plParsingRulesJson');


    // === The list of types ===

    async function refreshList(): Promise<void> {
        const token = ++listing;
        const result = await api.get<ProductType[]>('ProductTypes');

        if (token !== listing)
            return;

        if (api.failed(result))
            return showBanner(byId('plTypesBanner'), result.message);

        state.types = result.data;
        renderPicker();
        products.setTypes(state.types.map(t => t.name));
    }

    function renderPicker(): void {
        clear(picker);

        for (const type of state.types) {
            const count = type.productIds?.length ?? 0;
            const option = el('option', { text: `${type.name} · ${count} product${count === 1 ? '' : 's'}`, attrs: { value: type.name } });

            option.selected = type.name === state.selected;
            picker.appendChild(option);
        }

        show(byId('plNoTypes'), state.types.length === 0);
    }

    function anyDirty(): boolean {
        return rules.dirty || sources.dirty || sensors.dirty || queries.dirty;
    }

    picker.addEventListener('change', () => {
        const name = picker.value;

        if (name === state.selected)
            return;

        if (anyDirty() && !window.confirm('The type has unsaved changes. Drop them?')) {
            renderPicker();
            return;
        }

        void selectType(name);
    });


    // === A type ===

    // Until the new type is read, nothing of the one before stays on the page to be saved.
    async function selectType(name: string | null): Promise<void> {
        selection++;
        state.selected = name;
        state.type = null;
        rules.reset({ parsingRules: [], maskingRules: [], classRoutes: [], defaultClass: null }, 0);
        sources.reset([], 0);
        sensors.reset([], 0);
        queries.reset([], 0);
        state.raw = false;

        for (const id of ['plRulesConflict', 'plTypeSourcesConflict', 'plSensorsConflict', 'plQueriesConflict', 'plSensorsResult', 'plQueriesResult'])
            show(byId(id), false);

        clearErrors(byId('plType'), typeSummary);
        clear(byId('plQueryLinks'));
        show(byId('plHostRules'), false);
        clear(byId('plPreviewResults'));
        setText(byId('plPreviewSummary'), '');
        renderPicker();
        render();
        onChange();

        if (!name)
            return;

        await Promise.all([loadType(), loadSensors(), loadQueries()]);
    }

    async function loadType(): Promise<void> {
        const name = state.selected;
        const token = selection;

        if (!name)
            return;

        const result = await api.get<ProductType>('ProductType', { name });

        if (token !== selection)
            return;

        if (api.failed(result)) {
            showBanner(byId('plTypesBanner'), result.message);
            return;
        }

        applyType(result.data, token, null);
    }

    // previous: the type's revision this page's own write was made against (null: a read). Two answers for the same type
    // apply in revision order; a clean draft follows the answer, a dirty one keeps its base unless the answer is exactly
    // one revision after it (only this page's own write happened since).
    function applyType(type: ProductType, token: number, previous: number | null): boolean {
        if (token !== selection || type.name !== state.selected)
            return false;

        if (state.type?.name === type.name && type.revision < state.type.revision)
            return false;

        const follows = previous !== null && type.revision === previous + 1;

        state.type = type;

        if (!rules.dirty) {
            rules.reset({
                parsingRules: type.parsingRules ?? [],
                maskingRules: type.maskingRules ?? [],
                classRoutes: type.classRoutes ?? [],
                defaultClass: type.defaultClass ?? null,
            }, type.revision);
            state.raw = !structuredCovers(rules.items.parsingRules);
            show(byId('plRulesConflict'), false);
        }
        else if (follows && rules.base === previous)
            rules.base = type.revision;

        if (!sources.dirty) {
            sources.reset(type.sources ?? [], type.revision);
            show(byId('plTypeSourcesConflict'), false);
        }
        else if (follows && sources.base === previous)
            sources.base = type.revision;

        render();
        return true;
    }

    function render(): void {
        const type = state.type;

        show(byId('plTypeEmpty'), !type);
        show(byId('plType'), !!type);
        renderSections();

        if (!type)
            return;

        setText(byId('plTypeName'), type.name);
        setText(byId('plTypeRevision'), String(type.revision));
        setText(byId('plTypeProducts'), productsText(type));

        const description = byId<HTMLInputElement>('plTypeDescription');

        if (document.activeElement !== description)
            description.value = type.description ?? '';

        renderRules();
        renderTypeSources();
        renderTypeMasking();
        renderGlobalMasking();
        renderSensorList();
        renderQueryList();
        renderProductPickers();
    }

    function productsText(type: ProductType): string {
        const names = (type.productIds ?? []).map(productName);

        return names.length === 0 ? 'no product has the type' : `products: ${names.join(', ')}`;
    }

    function productName(productId: string): string {
        return products.products().find(p => p.productId === productId)?.productName ?? productId;
    }


    // === Sections ===

    function renderSections(): void {
        document.querySelectorAll<HTMLElement>('#plTypeSections [data-pl-section]').forEach(button =>
            button.classList.toggle('active', button.dataset.plSection === state.section));
        document.querySelectorAll<HTMLElement>('[data-pl-section-pane]').forEach(pane =>
            show(pane, pane.dataset.plSectionPane === state.section));
    }

    document.querySelectorAll<HTMLElement>('#plTypeSections [data-pl-section]').forEach(button =>
        button.addEventListener('click', () => {
            state.section = button.dataset.plSection ?? Sections[0];
            renderSections();
            onChange();
        }));


    // === Create, describe, delete ===

    byId('plCreateType').addEventListener('click', async () => {
        const card = byId('plTypeCreateCard');
        const summary = byId('plTypeCreateSummary');
        const nameInput = byId<HTMLInputElement>('plNewTypeName');
        const descriptionInput = byId<HTMLInputElement>('plNewTypeDescription');

        if (anyDirty() && !window.confirm('The open type has unsaved changes. Drop them?'))
            return;

        const result = await whileSaving(card, () => api.post<ProductType>('CreateProductType', {},
            { name: nameInput.value.trim(), description: descriptionInput.value.trim() || null }));

        if (api.failed(result))
            return reportFailure(card, result, summary);

        clearErrors(card, summary);
        nameInput.value = '';
        descriptionInput.value = '';
        await refreshList();
        await selectType(result.data.name);
    });

    byId('plTypeDescriptionSave').addEventListener('click', async () => {
        const type = state.type;

        if (!type)
            return;

        const card = byId('plTypeHeaderCard');
        const previous = type.revision;
        const token = selection;
        const value = byId<HTMLInputElement>('plTypeDescription').value.trim();
        const result = await whileSaving(card, () => api.post<ProductType>('UpdateProductType', { name: type.name }, { description: value || null }));

        if (token !== selection)
            return;

        if (api.failed(result))
            return reportFailure(card, result, typeSummary);

        clearErrors(card, typeSummary);
        byId<HTMLInputElement>('plTypeDescription').blur();
        applyType(result.data, token, previous);
        void refreshList();
    });

    byId('plTypeDelete').addEventListener('click', async () => {
        const type = state.type;

        if (!type || !window.confirm(`Delete the product type '${type.name}' with its rules, sources, sensors from logs and saved queries? ` +
            'A type that products still have cannot be deleted.'))
            return;

        const token = selection;
        const result = await whileSaving(byId('plTypeHeaderCard'), () => api.post<ProductType>('DeleteProductType', { name: type.name }));

        if (token !== selection)
            return;

        if (api.failed(result))
            return reportFailure(byId('plTypeHeaderCard'), result, typeSummary);

        await selectType(null);
        await refreshList();
    });


    // === Rules: parsing rules, class routes, what is not kept ===

    function rulesOptions(idPrefix: string, keyPrefix: string): ListOptions {
        return { idPrefix, keyPrefix, onChange: () => rules.setDirty(true), rerender: renderRules };
    }

    function choices(): ClassChoices {
        return {
            classes: (state.store?.classes ?? []).map(c => c.name),
            storeDefault: state.store?.defaultClass ?? null,
        };
    }

    function renderRules(): void {
        const structured = byId('plParsingRules');

        show(structured, !state.raw);
        show(byId('plAddRule'), !state.raw);
        show(byId('plParsingRulesRaw'), state.raw);
        setText(byId('plRulesRawToggle'), state.raw ? 'Back to the editor' : 'Edit as JSON');

        if (state.raw) {
            if (rawText.dataset.plFor !== String(selection) || !rules.dirty)
                rawText.value = JSON.stringify(rules.items.parsingRules, null, 2);

            rawText.dataset.plFor = String(selection);
            clear(structured);
        }
        else
            renderParsingRules(structured, rules.items.parsingRules, rulesOptions('plRule', 'parsingRules'));

        renderRoutes(byId('plClassRoutes'), rules.items.classRoutes, choices(), rulesOptions('plRoute', 'classRoutes'));

        const defaultBox = byId('plDefaultClassBox');

        clear(defaultBox);
        defaultBox.appendChild(classField({ id: 'plDefaultClass', label: 'Default class (lines no route picks)', errorKey: 'defaultClass', column: 'col-md-5' },
            choices(), rules.items.defaultClass, true, value => {
                rules.items.defaultClass = value;
                rules.setDirty(true);
            }));

        setText(byId('plStoreNote'), storeNote());

        const drops = byId('plDrops');

        if (state.raw) {
            clear(drops);
            drops.appendChild(el('tr', {}, el('td', { className: 'text-muted small', text: 'The rules are edited as JSON: go back to the editor to see what is not kept.', attrs: { colspan: '5' } })));
        }
        else
            renderDrops(drops, rules.items.parsingRules, rulesOptions('plDrop', 'parsingRules'));

        setEnabled(byId<HTMLButtonElement>('plAddDrop'), !state.raw);
    }

    function storeNote(): string {
        const store = state.store;

        if (!store)
            return '';

        if (store.mode === 'off' || store.classes.length === 0)
            return 'No log store is configured: the class names are not checked against it.';

        return 'Classes of the store: ' + store.classes.map(c => `${c.name} (${c.retentionDays === null ? 'retention unknown' : `${c.retentionDays} days`}` +
            `${c.maxDisk ? `, at most ${c.maxDisk}` : ''})`).join(', ') + '. A route sends the lines of matching applications and logs to its class.';
    }

    byId('plAddRule').addEventListener('click', () => {
        rules.items.parsingRules.push(newRule());
        rules.setDirty(true);
        renderRules();
    });

    byId('plAddRoute').addEventListener('click', () => {
        rules.items.classRoutes.push({ application: '*', log: '*', class: choices().classes[0] ?? null });
        rules.setDirty(true);
        renderRules();
    });

    // The JSON of the parsing rules: an array, or an error shown on the text area.
    function parseRaw(): ParsingRule[] | null {
        const error = byId('plParsingRulesJsonError');

        try {
            const parsed: unknown = JSON.parse(rawText.value);

            if (!Array.isArray(parsed))
                throw new Error('The parsing rules are a JSON array.');

            rawText.classList.remove('is-invalid');
            setText(error, '');
            return parsed as ParsingRule[];
        }
        catch (problem) {
            rawText.classList.add('is-invalid');
            setText(error, problem instanceof Error ? problem.message : String(problem));
            return null;
        }
    }

    byId('plRulesRawToggle').addEventListener('click', () => {
        if (!state.raw) {
            state.raw = true;
            rawText.value = JSON.stringify(rules.items.parsingRules, null, 2);
            rawText.dataset.plFor = String(selection);
            renderRules();
            return;
        }

        const parsed = parseRaw();

        if (!parsed)
            return;

        rules.items.parsingRules = parsed;

        if (!structuredCovers(parsed)) {
            setText(byId('plParsingRulesJsonError'), 'The JSON holds steps or members the editor does not show: keep editing it here.');
            return;
        }

        state.raw = false;
        renderRules();
    });

    rawText.addEventListener('input', () => {
        rules.setDirty(true);
        rawText.classList.remove('is-invalid');
    });

    byId('plAddDrop').addEventListener('click', () => {
        const application = byId<HTMLInputElement>('plDropApplication');
        const log = byId<HTMLInputElement>('plDropLog');
        const field = byId<HTMLInputElement>('plDropField');
        const values = byId<HTMLTextAreaElement>('plDropValues');
        const list = linesOf(values.value);

        if (!field.value.trim() || !list)
            return showSummary(typeSummary, 'A drop needs the field it reads and at least one value.', []);

        rules.items.parsingRules.push({
            application: application.value.trim() || '*',
            log: log.value.trim() || '*',
            steps: [{ kind: 'drop', field: field.value.trim(), values: list }],
        });

        application.value = '';
        log.value = '';
        values.value = '';
        rules.setDirty(true);
        renderRules();
    });

    async function saveRules(): Promise<void> {
        const type = state.type;

        if (!type)
            return;

        if (state.raw) {
            const parsed = parseRaw();

            if (!parsed)
                return showSummary(typeSummary, 'The parsing rules are not valid JSON: nothing was sent.', []);

            rules.items.parsingRules = parsed;
        }

        if (hasLocalErrors(rulesScope))
            return showSummary(typeSummary, 'Correct the marked fields first: they are not in the draft.', []);

        const token = selection;
        const base = rules.base;
        const result = await whileSaving(rulesScope, () => api.post<ProductType>('SetProductTypeRules', { name: type.name }, {
            parsingRules: rules.items.parsingRules,
            maskingRules: rules.items.maskingRules,
            classRoutes: rules.items.classRoutes,
            defaultClass: rules.items.defaultClass,
            expectedRevision: base,
        }));

        if (token !== selection)
            return;

        if (api.failed(result)) {
            if (result.status === 409)
                return conflict('plRulesConflict', 'plRulesConflictText', result, rulesScope, typeSummary);

            return reportFailure(rulesScope, result, typeSummary);
        }

        clearErrors(rulesScope, typeSummary);
        rules.setDirty(false);
        applyType(result.data, token, base);
        void refreshList();
    }

    byId('plRulesSave').addEventListener('click', () => void saveRules());
    byId('plTypeMaskingSave').addEventListener('click', () => void saveRules());

    byId('plRulesReload').addEventListener('click', async () => {
        rules.setDirty(false);
        clearErrors(rulesScope, typeSummary);
        await loadType();
    });

    // What the hosts of a product of the type get from the saved rules.
    byId('plHostRulesShow').addEventListener('click', async () => {
        const productId = byId<HTMLSelectElement>('plHostRulesProduct').value;
        const out = byId('plHostRules');
        const token = selection;

        if (!productId)
            return;

        const result = await api.get<HostRules>('HostRules', { productId });

        if (token !== selection)
            return;

        setText(out, api.failed(result) ? result.message : `Revision ${result.data.revision}\n${JSON.stringify(result.data.transforms, null, 2)}`);
        show(out, true);
    });

    // === The preview of the draft (step 8.5) ===

    const previewFromStore = (): boolean => byId<HTMLInputElement>('plPreviewStore').checked;

    for (const id of ['plPreviewPasted', 'plPreviewStore'])
        byId(id).addEventListener('change', () => show(byId('plPreviewPastedBox'), !previewFromStore()));

    // The draft as it is on the page, saved or not, against pasted lines or the store's recent ones. The rules editor is
    // locked while the request is out, like a save: the answer is for the draft that was sent.
    async function previewRules(): Promise<void> {
        const type = state.type;

        if (!type)
            return;

        let parsingRules = rules.items.parsingRules;

        if (state.raw) {
            const parsed = parseRaw();

            if (!parsed)
                return showSummary(typeSummary, 'The parsing rules are not valid JSON: nothing was sent.', []);

            parsingRules = parsed;
        }

        if (hasLocalErrors(rulesScope))
            return showSummary(typeSummary, 'Correct the marked fields first: they are not in the draft.', []);

        const fromStore = previewFromStore();
        const application = byId<HTMLInputElement>('plPreviewApplication').value.trim();
        const log = byId<HTMLInputElement>('plPreviewLog').value.trim();
        const lines = fromStore ? [] : pastedLines(byId<HTMLTextAreaElement>('plPreviewLines').value, application, log);

        if (!fromStore && lines.length === 0)
            return showSummary(typeSummary, 'Paste at least one line to preview.', []);

        if (lines.length > MaxPreviewLines)
            return showSummary(typeSummary, `At most ${MaxPreviewLines} lines are previewed at a time.`, []);

        const token = selection;
        const result = await whileSaving(rulesScope, () => api.post<RulesPreview>('PreviewProductTypeRules', { name: type.name }, {
            rules: {
                parsingRules,
                maskingRules: rules.items.maskingRules,
                classRoutes: rules.items.classRoutes,
                defaultClass: rules.items.defaultClass,
            },
            lines: fromStore ? null : lines,
            fromStore,
        }));

        if (token !== selection)
            return;

        const out = byId('plPreviewResults');

        if (api.failed(result)) {
            clear(out);
            setText(byId('plPreviewSummary'), '');
            return reportFailure(rulesScope, result, typeSummary);
        }

        clearErrors(rulesScope, typeSummary);
        renderPreview(byId('plPreviewSummary'), out, result.data);
    }

    byId('plPreviewRun').addEventListener('click', () => void previewRules());

    function renderProductPickers(): void {
        for (const id of ['plHostRulesProduct', 'plQueryLinksProduct']) {
            const select = byId<HTMLSelectElement>(id);
            const current = select.value;

            clear(select);

            const ids = state.type?.productIds ?? [];

            if (ids.length === 0)
                select.appendChild(el('option', { text: 'No product has the type', attrs: { value: '' } }));

            for (const productId of ids) {
                const option = el('option', { text: productName(productId), attrs: { value: productId } });
                option.selected = productId === current;
                select.appendChild(option);
            }
        }
    }


    // === Sources of the type ===

    function renderTypeSources(): void {
        renderSourceList(byId('plTypeSourcesList'), sources.items, {
            idPrefix: 'plTSrc',
            onChange: () => sources.setDirty(true),
            rerender: renderTypeSources,
        }, 'The type has no sources.');
    }

    byId('plAddTypeSource').addEventListener('click', () => {
        const source = newSource(sources.items, byId<HTMLSelectElement>('plNewTypeSourceKind').value);

        if (source)
            sources.items.push(source);

        sources.setDirty(true);
        renderTypeSources();
    });

    byId('plTypeSourcesSave').addEventListener('click', async () => {
        const type = state.type;
        const card = byId('plTypeSourcesCard');
        const summary = byId('plTypeSourcesSummary');

        if (!type)
            return;

        if (hasLocalErrors(card))
            return showSummary(summary, 'Correct the marked fields first: they are not in the draft.', []);

        const token = selection;
        const base = sources.base;
        const result = await whileSaving(card, () => api.post<ProductType>('SetProductTypeSources', { name: type.name },
            { sources: sourcesForWrite(sources.items), expectedRevision: base }));

        if (token !== selection)
            return;

        if (api.failed(result)) {
            if (result.status === 409)
                return conflict('plTypeSourcesConflict', 'plTypeSourcesConflictText', result, card, summary);

            return reportFailure(card, result, summary);
        }

        clearErrors(card, summary);
        sources.setDirty(false);
        applyType(result.data, token, base);
    });

    byId('plTypeSourcesReload').addEventListener('click', async () => {
        sources.setDirty(false);
        clearErrors(byId('plTypeSourcesCard'), byId('plTypeSourcesSummary'));
        await loadType();
    });


    // === Masking: the type's (in its rules) and that of all types ===

    function renderTypeMasking(): void {
        renderMaskingList(byId('plTypeMasking'), rules.items.maskingRules, {
            idPrefix: 'plTMask',
            keyPrefix: 'maskingRules',
            onChange: () => rules.setDirty(true),
            rerender: renderTypeMasking,
        }, 'The type has no masking of its own.');
    }

    byId('plAddTypeMasking').addEventListener('click', () => {
        rules.items.maskingRules.push(newMaskingRule(byId<HTMLSelectElement>('plNewTypeMaskingKind').value));
        rules.setDirty(true);
        renderTypeMasking();
    });

    function renderGlobalMasking(): void {
        renderMaskingList(byId('plGlobalMasking'), globalMasking.items, {
            idPrefix: 'plGMask',
            keyPrefix: 'rules',
            onChange: () => globalMasking.setDirty(true),
            rerender: renderGlobalMasking,
        }, 'No masking of all types.');
        setText(byId('plGlobalMaskingRevision'), String(globalMasking.base));
    }

    async function loadGlobalMasking(): Promise<void> {
        const result = await api.get<MaskingRules>('MaskingRules');

        if (api.failed(result))
            return showBanner(byId('plGlobalMaskingBanner'), result.message);

        showBanner(byId('plGlobalMaskingBanner'), unreadableText(result.data.unreadableRows));

        if (!globalMasking.dirty) {
            globalMasking.reset(result.data.rules ?? [], result.data.revision);
            show(byId('plGlobalMaskingConflict'), false);
        }

        renderGlobalMasking();
    }

    byId('plAddGlobalMasking').addEventListener('click', () => {
        globalMasking.items.push(newMaskingRule(byId<HTMLSelectElement>('plNewGlobalMaskingKind').value));
        globalMasking.setDirty(true);
        renderGlobalMasking();
    });

    byId('plGlobalMaskingSave').addEventListener('click', async () => {
        const card = byId('plGlobalMaskingCard');
        const summary = byId('plGlobalMaskingSummary');

        if (hasLocalErrors(card))
            return showSummary(summary, 'Correct the marked fields first: they are not in the draft.', []);

        if (!window.confirm('The masking of all types applies to the hosts of every product. Save it?'))
            return;

        const result = await whileSaving(card, () =>
            api.post<MaskingRules>('SetMaskingRules', {}, { rules: globalMasking.items, expectedRevision: globalMasking.base }));

        if (api.failed(result)) {
            if (result.status === 409)
                return conflict('plGlobalMaskingConflict', 'plGlobalMaskingConflictText', result, card, summary);

            return reportFailure(card, result, summary);
        }

        clearErrors(card, summary);
        globalMasking.reset(result.data.rules ?? [], result.data.revision);
        renderGlobalMasking();
    });

    byId('plGlobalMaskingReload').addEventListener('click', async () => {
        globalMasking.setDirty(false);
        clearErrors(byId('plGlobalMaskingCard'), byId('plGlobalMaskingSummary'));
        await loadGlobalMasking();
    });


    // === Sensors from logs ===

    function renderSensorList(): void {
        renderSensors(byId('plSensors'), sensors.items, {
            idPrefix: 'plSensor',
            keyPrefix: 'sensors',
            onChange: () => sensors.setDirty(true),
            rerender: renderSensorList,
        });
    }

    async function loadSensors(): Promise<void> {
        const name = state.selected;
        const token = selection;

        if (!name)
            return;

        const result = await api.get<TypeSensors>('ProductTypeSensors', { name });

        if (token !== selection)
            return;

        showBanner(byId('plSensorsBanner'), api.failed(result) ? result.message : null);

        if (!api.failed(result) && !sensors.dirty) {
            sensors.reset(result.data.sensors ?? [], result.data.revision);
            show(byId('plSensorsConflict'), false);
        }

        renderSensorList();
    }

    byId('plAddSensor').addEventListener('click', () => {
        sensors.items.push(newSensor());
        sensors.setDirty(true);
        renderSensorList();
    });

    byId('plSensorsSave').addEventListener('click', async () => {
        const type = state.type;
        const card = byId('plSensorsCard');
        const summary = byId('plSensorsSummary');
        const outcome = byId('plSensorsResult');

        if (!type)
            return;

        if (hasLocalErrors(card))
            return showSummary(summary, 'Correct the marked fields first: they are not in the draft.', []);

        const token = selection;

        show(outcome, true);
        setText(outcome, 'Saving: the store checks each filter first…');

        const result = await whileSaving(card, () => api.post<TypeSensors>('SetProductTypeSensors', { name: type.name },
            { sensors: sensorsForWrite(sensors.items), expectedRevision: sensors.base }));

        if (token !== selection)
            return;

        if (api.failed(result)) {
            setText(outcome, result.status === 422 ? 'Not saved: the marked fields were refused (by the checks or by the store).' : 'Not saved.');

            if (result.status === 409)
                return conflict('plSensorsConflict', 'plSensorsConflictText', result, card, summary);

            return reportFailure(card, result, summary);
        }

        clearErrors(card, summary);
        sensors.reset(result.data.sensors ?? [], result.data.revision);
        setText(outcome, checkedText('filter', result.data.unchecked));
        renderSensorList();
    });

    byId('plSensorsReload').addEventListener('click', async () => {
        sensors.setDirty(false);
        clearErrors(byId('plSensorsCard'), byId('plSensorsSummary'));
        await loadSensors();
    });


    // === Saved queries ===

    function renderQueryList(): void {
        renderQueries(byId('plQueries'), queries.items, {
            idPrefix: 'plQuery',
            keyPrefix: 'queries',
            onChange: () => queries.setDirty(true),
            rerender: renderQueryList,
        });
    }

    async function loadQueries(): Promise<void> {
        const name = state.selected;
        const token = selection;

        if (!name)
            return;

        const result = await api.get<TypeQueries>('ProductTypeQueries', { name });

        if (token !== selection)
            return;

        showBanner(byId('plQueriesBanner'), api.failed(result) ? result.message : null);

        if (!api.failed(result) && !queries.dirty) {
            queries.reset(result.data.queries ?? [], result.data.revision);
            show(byId('plQueriesConflict'), false);
        }

        renderQueryList();
    }

    byId('plAddQuery').addEventListener('click', () => {
        queries.items.push(newQuery());
        queries.setDirty(true);
        renderQueryList();
    });

    byId('plQueriesSave').addEventListener('click', async () => {
        const type = state.type;
        const card = byId('plQueriesCard');
        const summary = byId('plQueriesSummary');
        const outcome = byId('plQueriesResult');

        if (!type)
            return;

        if (hasLocalErrors(card))
            return showSummary(summary, 'Correct the marked fields first: they are not in the draft.', []);

        const token = selection;

        show(outcome, true);
        setText(outcome, 'Saving: the store checks each query first…');

        const result = await whileSaving(card, () => api.post<TypeQueries>('SetProductTypeQueries', { name: type.name },
            { queries: queriesForWrite(queries.items), expectedRevision: queries.base }));

        if (token !== selection)
            return;

        if (api.failed(result)) {
            setText(outcome, result.status === 422 ? 'Not saved: the marked fields were refused (by the checks or by the store).' : 'Not saved.');

            if (result.status === 409)
                return conflict('plQueriesConflict', 'plQueriesConflictText', result, card, summary);

            return reportFailure(card, result, summary);
        }

        clearErrors(card, summary);
        queries.reset(result.data.queries ?? [], result.data.revision);
        setText(outcome, checkedText('query', result.data.unchecked));
        renderQueryList();
    });

    byId('plQueriesReload').addEventListener('click', async () => {
        queries.setDirty(false);
        clearErrors(byId('plQueriesCard'), byId('plQueriesSummary'));
        await loadQueries();
    });

    byId('plQueryLinksShow').addEventListener('click', async () => {
        const productId = byId<HTMLSelectElement>('plQueryLinksProduct').value;
        const token = selection;

        if (!productId)
            return;

        const result = await api.get<ProductQueryLinks>('ProductQueryLinks', { productId });

        if (token !== selection)
            return;

        if (api.failed(result)) {
            showBanner(byId('plQueryLinksBanner'), result.message);
            clear(byId('plQueryLinks'));
            return;
        }

        showBanner(byId('plQueryLinksBanner'), unreadableText(result.data.unreadableRows)
            ?? (queries.dirty ? 'These are the saved queries; the draft above is not saved yet.' : null));
        renderQueryLinks(byId('plQueryLinks'), result.data);
    });


    // === Shared ===

    // The store's own check of a save: what it could not check in time is saved unchecked.
    function checkedText(what: string, notChecked: string[] | undefined): string {
        if (notChecked && notChecked.length > 0)
            return `Saved. The store could not check these in time, so they were saved unchecked: ${notChecked.join(', ')}.`;

        if (!state.store || state.store.mode === 'off')
            return `Saved. No log store is configured: no ${what} was checked by a store.`;

        return `Saved. The store checked every ${what}.`;
    }

    function conflict(bannerId: string, textId: string, failure: api.ApiFail, scope: Scope, summary: HTMLElement): void {
        clearErrors(scope, summary);
        setText(byId(textId), `Changed by someone else: ${failure.message} Your draft is kept.`);
        show(byId(bannerId), true);
    }

    async function loadStore(): Promise<void> {
        const result = await api.get<LogStore>('Store');

        if (api.failed(result))
            return showBanner(byId('plTypesBanner'), result.message);

        state.store = result.data;

        if (state.type)
            renderRules();
    }

    renderSections();

    return {
        load: async () => {
            if (state.loaded) {
                await refreshList();
                return;
            }

            state.loaded = true;
            await Promise.all([refreshList(), loadStore(), loadGlobalMasking()]);

            if (data.typeName && !state.selected)
                await selectType(data.typeName);
        },
        current: () => ({ type: state.selected, section: state.section }),
    };
}
