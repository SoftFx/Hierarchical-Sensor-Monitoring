// The editable card of a source category on "Logs of a type" (#2118, owner 2026-12-13): what a category reads has one
// owner, the type when the product has one, else the product itself. A source of that owner (a type's source, or a
// product's own source when it has no type) is edited here as the prototype's category card: its module and category
// (the fields module and kind of its lines) and one field by what it reads (files: a folder and its masks; journal: units;
// containers: name prefixes; Event Log: channels). The kind of source is chosen while the category is new; a saved one
// keeps it, since its id is the host's read position. Fields not shown are kept as stored.

import { LogSource } from './api';
import { append, el } from './dom';

export const SourceKindNames: Record<string, string> = {
    folder: 'Files in a folder',
    journal: 'Journal units',
    containers: 'Containers',
    windowsEventLog: 'Windows Event Log',
};

// What a source reads, by kind: the field of the source, its label and the hint of the input.
interface ListField { field: string; label: string; placeholder: string; title: string }

const ListFields: Record<string, ListField> = {
    folder: { field: 'include', label: 'Files to read', placeholder: '*.log, Archives/*.zip', title: 'File masks under the folder, separated by commas.' },
    journal: { field: 'units', label: 'Journal units', placeholder: 'ssh.service, cron.service', title: 'The systemd units whose journal is read, separated by commas.' },
    containers: { field: 'includeNames', label: 'Containers', placeholder: 'web-, db-', title: 'Prefixes of the container names that are read, separated by commas.' },
    windowsEventLog: { field: 'channels', label: 'Event Log channels', placeholder: 'Application', title: 'The Windows Event Log channels that are read, separated by commas.' },
};

export function listOf(source: LogSource, field: string): string[] {
    const value = source[field];

    return Array.isArray(value) ? value.map(v => String(v)) : [];
}

// "a, b,, c" -> ["a", "b", "c"]: commas or new lines separate the items.
export function parseList(text: string): string[] {
    return text.split(/[,\n]/).map(item => item.trim()).filter(item => item.length > 0);
}

// A new category of the given kind in a module, without an id: the server gives it one.
export function newSource(kind: string, module: string): LogSource {
    const source: LogSource = { kind, origin: 'administrator', enabled: true, module, logKind: '' };

    if (kind === 'folder')
        source.path = '';

    source[ListFields[kind]?.field ?? 'include'] = [];

    return source;
}

export interface SourceCardOptions {
    source: LogSource;
    // The key of the source in the write, for the field errors of a refused one: "sources[<index>]".
    errorKey: string;
    ownerLabel: string;
    state: HTMLElement;
    stateDetail: string | null;
    // A note under the fields (for a product without a type: parsing is set on a type).
    note: HTMLElement | null;
    onChange: (titleChanged: boolean) => void;
    onRemove: () => void;
}

function input(value: string, key: string, label: string, options: { monospace?: boolean; placeholder?: string; title?: string } = {}): HTMLInputElement {
    const node = el('input', {
        className: `form-control form-control-sm${options.monospace === false ? '' : ' font-monospace'}`,
        attrs: { 'data-error-key': key, 'aria-label': label, autocomplete: 'off', spellcheck: 'false', ...(options.placeholder ? { placeholder: options.placeholder } : {}), ...(options.title ? { title: options.title } : {}) },
    });
    node.value = value;
    return node;
}

function field(label: string, control: HTMLElement, wide = false): HTMLElement {
    return el('div', { className: wide ? 'col-12' : 'col-md-6' }, el('label', { className: 'form-label pl-label', text: label }), control);
}

export function sourceCard(options: SourceCardOptions): HTMLElement {
    const { source, errorKey } = options;
    const isNew = !source.id;
    const card = el('div', { attrs: { 'data-pl-own-card': source.id ?? 'new' } });
    const title = el('h6', { className: 'mb-0 pl-card-title' });

    function renderTitle(): void {
        title.replaceChildren(source.module || '(module)', el('span', { className: 'text-body-secondary fw-normal', text: ' / ' }), source.logKind || '(new category)');
    }

    renderTitle();

    const module = input(source.module ?? '', `${errorKey}.module`, 'Module', { placeholder: 'journal' });
    module.addEventListener('input', () => { source.module = module.value; renderTitle(); options.onChange(true); });

    const kind = input(source.logKind ?? '', `${errorKey}.logKind`, 'Category (kind)', { placeholder: 'system', title: 'The value of the field kind of its lines.' });
    kind.addEventListener('input', () => { source.logKind = kind.value; renderTitle(); options.onChange(true); });

    const reads = el('div', { className: 'row g-2 mt-0', attrs: { 'data-pl-own-reads': source.kind } });

    function renderReads(): void {
        reads.replaceChildren();

        if (source.kind === 'folder') {
            const path = input(String(source.path ?? ''), `${errorKey}.path`, 'Folder', { placeholder: '/var/log/app', title: 'An absolute folder on the host.' });
            path.addEventListener('input', () => { source.path = path.value; options.onChange(false); });
            reads.appendChild(field('Folder', path));
        }

        const list = ListFields[source.kind];

        if (list) {
            const items = input(listOf(source, list.field).join(', '), `${errorKey}.${list.field}`, list.label, { placeholder: list.placeholder, title: list.title });
            items.addEventListener('input', () => { source[list.field] = parseList(items.value); options.onChange(false); });
            reads.appendChild(field(list.label, items, source.kind !== 'folder'));
        }
    }

    // The kind of source while the category is new; a saved one keeps its kind.
    let kindControl: HTMLElement;

    if (isNew) {
        const select = el('select', { className: 'form-select form-select-sm', attrs: { 'aria-label': 'Reads', 'data-error-key': `${errorKey}.kind`, 'data-pl-own-kind-select': '' } });

        for (const [value, text] of Object.entries(SourceKindNames))
            select.appendChild(el('option', { text, attrs: { value } }));

        select.value = source.kind;
        select.addEventListener('change', () => {
            const fresh = newSource(select.value, source.module ?? '');

            for (const name of Object.keys(source))
                if (name !== 'module' && name !== 'logKind')
                    delete source[name];

            Object.assign(source, { ...fresh, module: source.module, logKind: source.logKind });
            renderReads();
            options.onChange(false);
        });
        kindControl = select;
    }
    else
        kindControl = el('div', { className: 'pl-readonly', text: SourceKindNames[source.kind] ?? source.kind, attrs: { 'aria-readonly': 'true', title: 'A saved category keeps what it reads: its id is where the hosts keep their read positions.' } });

    renderReads();

    append(card,
        el('div', { className: 'd-flex align-items-baseline justify-content-between gap-2 mb-2' }, title),
        el('div', { className: 'row g-2' }, field('Module', module), field('Category (kind)', kind)),
        el('div', { className: 'row g-2 mt-0' }, field('Reads', kindControl), field('Set on', el('div', { className: 'pl-readonly', text: options.ownerLabel, attrs: { 'aria-readonly': 'true' } }))),
        reads,
        el('hr', { className: 'my-3' }),
        el('div', { className: 'd-flex align-items-baseline gap-2 mb-1', attrs: { 'data-pl-own-state': '' } }, el('span', { className: 'pl-label mb-0', text: 'State' }), options.state),
        options.stateDetail ? el('div', { className: 'pl-muted pl-small text-break mb-2', text: options.stateDetail }) : null,
        options.note,
        el('div', { className: 'text-end mt-1' },
            el('button', { className: 'btn btn-link btn-sm p-0 text-danger pl-small-link', text: 'Remove the category', attrs: { type: 'button', 'data-pl-own-remove': '' } })));

    card.querySelector('[data-pl-own-remove]')!.addEventListener('click', options.onRemove);

    return card;
}
