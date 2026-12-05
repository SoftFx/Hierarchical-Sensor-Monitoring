// The source cards of the product logs page (#2043): one card per source with the fields of its kind (lists one per line),
// edited in place in a draft list. The Products tab edits a product's own sources with them, the Product types tab a
// type's. Paths, masks and names are data: they are shown as values and sent back as JSON.

import { LogSource } from './api';
import { append, button, el } from './dom';
import { checkField, FieldOptions, intField, listField, textField } from './fields';

type FieldType = 'text' | 'list' | 'int' | 'bool';
type FieldDef = [field: string, label: string, type: FieldType];

export const SourceKinds = ['folder', 'windowsEventLog', 'journal', 'containers'];

// The conventional sources a product reads without listing them; a listed entry with the id changes or switches one off.
export const ConventionSources = new Map<string, string>([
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

export interface SourceListOptions {
    // The ids of the controls: <prefix><index>_<field> and <prefix>Enabled<index>.
    idPrefix: string;
    // The draft changed (mark it dirty).
    onChange: () => void;
    // The list must be drawn again (a source was removed or changed its kind).
    rerender: () => void;
    // The 422 keys are <keyPrefix>[i].<field>; default "sources".
    keyPrefix?: string;
}

export function renderSourceList(list: HTMLElement, draft: LogSource[], options: SourceListOptions, emptyText: string): void {
    list.replaceChildren();

    if (draft.length === 0)
        list.appendChild(el('p', { className: 'text-muted small', text: emptyText }));

    draft.forEach((source, index) => list.appendChild(sourceCard(draft, source, index, options)));
}

// A new source of a kind, or the conventional one an id names (listed once, switched off: that is what listing it is for
// most of the time). Null: the conventional source is listed already.
export function newSource(draft: LogSource[], value: string): LogSource | null {
    if (ConventionSources.has(value))
        return draft.some(source => source.id === value) ? null : { id: value, kind: ConventionSources.get(value), enabled: false };

    return { kind: value, enabled: true };
}

// A copy for a write: the origin is answered, never sent.
export function sourcesForWrite(draft: LogSource[]): LogSource[] {
    return draft.map(source => {
        const copy: LogSource = { ...source };
        delete copy.origin;
        return copy;
    });
}

function sourceCard(draft: LogSource[], source: LogSource, index: number, options: SourceListOptions): HTMLElement {
    const key = `${options.keyPrefix ?? 'sources'}[${index}]`;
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
        options.onChange();
        options.rerender();
    });

    const enabledId = `${options.idPrefix}Enabled${index}`;
    const enabled = el('input', { className: 'form-check-input', attrs: { type: 'checkbox', id: enabledId } });
    enabled.checked = source.enabled !== false;
    enabled.addEventListener('change', () => {
        source.enabled = enabled.checked;
        options.onChange();
    });

    const header = el('div', { className: 'd-flex align-items-center gap-2 mb-2' },
        kind,
        el('span', { className: 'small text-muted text-break', text: source.id ? `id ${source.id}` : 'new source' }),
        el('div', { className: 'form-check ms-auto mb-0' },
            enabled,
            el('label', { className: 'form-check-label small', text: 'Enabled', attrs: { for: enabledId } })),
        button('Remove', 'btn btn-sm btn-outline-danger', () => {
            draft.splice(index, 1);
            options.onChange();
            options.rerender();
        }));

    const grid = el('div', { className: 'row g-2' });

    for (const def of [...CommonFields, ...(KindFields[source.kind] ?? [])]) {
        if (convention && def[0] === 'path')
            continue;

        grid.appendChild(sourceField(source, def, `${key}.${def[0]}`, `${options.idPrefix}${index}_${def[0]}`, options.onChange));
    }

    append(card, header, grid);

    return card;
}

function sourceField(source: LogSource, [field, label, type]: FieldDef, errorKey: string, id: string, onChange: () => void): HTMLElement {
    const options: FieldOptions = { id, label, errorKey, column: type === 'list' ? 'col-md-6' : 'col-md-4' };
    const set = (value: unknown) => {
        source[field] = value;
        onChange();
    };

    switch (type) {
        case 'bool':
            return checkField(options, source[field] === true, set);
        case 'list':
            return listField(options, source[field], set);
        case 'int':
            return intField(options, source[field], set);
        default:
            return textField(options, source[field], set);
    }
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
