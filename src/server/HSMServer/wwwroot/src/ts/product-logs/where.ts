// "Where the logs are" (#2118, the owner's mockup v3 of 2026-12-15): the pieces both simple tabs draw the same way. A
// module keeps its logs in a root folder (reported by the module, or entered on the product) and/or in containers (entered on the product, else the
// type's default container); a type's file category names files under the module's root folder, its container category
// reads the module's containers. Display only: what is read stays the server's.

import { DefaultContainer, ModuleContainer } from './api';
import { el } from './dom';

export interface ContainerEntry {
    name: string;
    prefix: boolean;
}

export const ThisName = 'This name';
export const NamesStartingWith = 'Names starting with';

export const EffectiveRule = "A host reads the product's own entry if there is one, otherwise the type's default.";

export function entryOf(container: ModuleContainer | DefaultContainer | null | undefined): ContainerEntry | null {
    return container?.name ? { name: container.name, prefix: !!container.prefix } : null;
}

// A Windows folder as the server tells one (WindowsPaths.LooksLikeWindows): a drive letter, or a share.
function windowsFolder(root: string): boolean {
    return /^[A-Za-z]:/.test(root) || root.startsWith('\\\\');
}

// A file mask with the separator of the folder's platform, as the server composes it: '/' under a Linux folder, '\'
// under a Windows one (HostConfigurationComposer).
export function maskFor(root: string, mask: string): string {
    return windowsFolder(root.trim()) ? mask.replace(/\//g, '\\') : mask.replace(/\\/g, '/');
}

// A root folder and a file mask as one path, with the separators of the folder's platform.
export function joinPath(root: string, mask: string): string {
    const trimmed = root.trim();
    const windows = windowsFolder(trimmed);
    const sep = windows ? '\\' : '/';
    // A Windows folder may end with either separator (D:/Logs/ or D:\Logs\): both are trimmed before the join.
    const base = windows ? trimmed.replace(/[\\/]+$/, '') : trimmed.replace(/\/+$/, '');

    return trimmed ? `${base}${sep}${maskFor(trimmed, mask)}` : maskFor(trimmed, mask);
}

// A full path: the root part muted, the mask part bold (mockup v3).
export function pathNode(root: string, mask: string): HTMLElement {
    const full = joinPath(root, mask);
    const shown = maskFor(root, mask);
    const rootPart = full.slice(0, full.length - shown.length);

    return el('span', { className: 'pl-path pl-full-path', attrs: { 'data-pl-path': full } },
        el('span', { className: 'pl-path-root', text: rootPart }),
        el('span', { className: 'pl-path-mask', text: shown }));
}

// A container entry as a chip: its name, and "(names starting with)" for a prefix.
export function containerChip(entry: ContainerEntry): HTMLElement {
    return el('span', { className: 'pl-chip', attrs: { 'data-pl-container-chip': entry.name } },
        entry.name, entry.prefix ? el('span', { className: 'pl-muted', text: ' (names starting with)' }) : null);
}

// The select of how a container name matches: the name itself, or every name starting with it.
export function matchSelect(prefix: boolean, label: string, onChange?: (prefix: boolean) => void): HTMLSelectElement {
    const select = el('select', { className: 'form-select form-select-sm pl-match-select', attrs: { 'aria-label': label } },
        el('option', { text: ThisName, attrs: { value: 'exact' } }),
        el('option', { text: NamesStartingWith, attrs: { value: 'prefix' } }));
    select.value = prefix ? 'prefix' : 'exact';

    if (onChange)
        select.addEventListener('change', () => onChange(select.value === 'prefix'));
    else
        select.disabled = true;

    return select;
}

// "Default from type <type>": the type's default is read (greyed, read-only).
export function defaultMark(typeName: string | null, text?: string): HTMLElement {
    return el('span', { className: 'pl-src pl-src-default', text: text ?? `Default from type ${typeName ?? ''}`.trim(),
        attrs: { title: "The product enters nothing for this module: its hosts read the type's default. Change copies it into an entry of this product." } });
}

// "Entered here": the product's own entry is read.
export function hereMark(text: string = 'Entered here', title?: string): HTMLElement {
    return el('span', { className: 'pl-src pl-src-here', text, attrs: { title: title ?? 'Entered on this product: read on every host of the product.' } });
}

// "Reported by the module": the folder its collector reported is read (read-only here).
export function reportedMark(): HTMLElement {
    return el('span', { className: 'pl-src pl-src-default', text: 'Reported by the module',
        attrs: { title: 'The module reported its folder through its collector. Change enters another folder on this product.' } });
}

// A kind of "Where the logs are" (Root folder, Containers): a label line, then what is entered, then what the type reads
// there, one look for both.
export function kindBlock(attrs: Record<string, string>, label: string, marks: (Node | null)[], isDefault: boolean, ...body: (Node | null)[]): HTMLElement {
    return el('div', { className: `pl-where-kind${isDefault ? ' pl-is-default' : ''}`, attrs },
        el('div', { className: 'pl-where-label' }, el('span', { className: 'pl-where-name', text: label }), ...marks),
        ...body);
}

// What the type reads in a kind: one line per category (its name, then what it reads), muted.
export function readsList(lines: [string, Node | string][], attrs: Record<string, string> = {}): HTMLElement {
    const node = el('div', { className: 'pl-where-reads', attrs });

    for (const [name, value] of lines)
        node.append(el('span', { className: 'pl-where-cat', text: name }), el('span', {}, value));

    return node;
}
