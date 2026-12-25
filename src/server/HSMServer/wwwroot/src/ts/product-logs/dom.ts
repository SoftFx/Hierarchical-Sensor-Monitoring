// Text-only DOM helpers of the product logs page (#2043). Log names, store names, source paths and descriptions come from
// outside (any holder of a write login can write any name to the store), so the page never parses data as markup: text
// goes through textContent and text nodes, attributes through setAttribute, and links are relative paths whose query
// values are encoded. Nothing here takes HTML.

export type Child = Node | string | null | undefined | false;

export interface ElementOptions {
    className?: string;
    text?: string | null;
    attrs?: Record<string, string>;
}

export function el<K extends keyof HTMLElementTagNameMap>(tag: K, options: ElementOptions = {}, ...children: Child[]): HTMLElementTagNameMap[K] {
    const node = document.createElement(tag);

    if (options.className)
        node.className = options.className;

    if (options.text !== undefined && options.text !== null)
        node.textContent = options.text;

    for (const [name, value] of Object.entries(options.attrs ?? {}))
        setAttr(node, name, value);

    append(node, ...children);

    return node;
}

export function append(node: Node, ...children: Child[]): void {
    for (const child of children) {
        if (child === null || child === undefined || child === false)
            continue;

        node.appendChild(typeof child === 'string' ? document.createTextNode(child) : child);
    }
}

// No event handler, inline style or document attribute can be set from data, and a URL attribute takes a relative path only.
export function setAttr(node: Element, name: string, value: string): void {
    const lower = name.toLowerCase();

    if (lower.startsWith('on') || lower === 'style' || lower === 'srcdoc')
        throw new Error(`The attribute '${name}' is not set by this page.`);

    if ((lower === 'href' || lower === 'src' || lower === 'action' || lower === 'formaction') && !isRelativePath(value))
        throw new Error(`The ${name} '${value}' is not a relative path.`);

    node.setAttribute(name, value);
}

export function isRelativePath(value: string): boolean {
    return value.startsWith('/') && !value.startsWith('//') && !value.startsWith('/\\');
}

// The address of an "Open logs" link, the one address of this page that may be absolute: with the setting "VictoriaLogs
// address" the server gives an http(s) one. Any other scheme (javascript:, data:) gives no link.
export function setLogsAddress(anchor: HTMLAnchorElement, address: string | null | undefined): boolean {
    const usable = !!address && (isRelativePath(address) || /^https?:\/\/[^/]/i.test(address));

    if (usable)
        anchor.setAttribute('href', address);
    else
        anchor.removeAttribute('href');

    return usable;
}

// A link to a path of this server; every query value is encoded.
export function link(path: string, query: Record<string, string>, text: string, className?: string): HTMLAnchorElement {
    const parts = Object.entries(query).map(([name, value]) => `${encodeURIComponent(name)}=${encodeURIComponent(value)}`);

    return el('a', { className, text, attrs: { href: path + (parts.length > 0 ? '?' + parts.join('&') : '') } });
}

export function byId<T extends HTMLElement = HTMLElement>(id: string): T {
    const node = document.getElementById(id);

    if (!node)
        throw new Error(`The page has no element '${id}'.`);

    return node as T;
}

type Lockable = HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement | HTMLButtonElement | HTMLFieldSetElement;

const Locked = 'data-pl-locked';

// An editor's write is in flight: its fields and buttons are disabled until `work` is done, because the answer replaces
// the draft and anything typed meanwhile would be lost; a second click cannot send it twice either. When applying the
// answer waits on anything, `work` covers the applying too. Only what this call disabled is enabled again, and a control
// the page enables or disables meanwhile goes through setEnabled, so the state it wanted is the one left after the lock.
export async function whileSaving<T>(scope: HTMLElement | HTMLElement[], work: () => Promise<T>): Promise<T> {
    const scopes = Array.isArray(scope) ? scope : [scope];
    const controls = scopes
        .flatMap(node => Array.from(node.querySelectorAll<Lockable>('input, textarea, select, button, fieldset')))
        .filter(control => !control.disabled);

    for (const control of controls) {
        control.disabled = true;
        control.setAttribute(Locked, '');
    }

    for (const node of scopes)
        node.setAttribute('aria-busy', 'true');

    try {
        return await work();
    }
    finally {
        for (const control of scopes.flatMap(node => Array.from(node.querySelectorAll<Lockable>(`[${Locked}]`)))) {
            control.disabled = false;
            control.removeAttribute(Locked);
        }

        for (const node of scopes)
            node.removeAttribute('aria-busy');
    }
}

// A tab that does one piece of work at a time. From the click to the answer shown everything in its fieldset is disabled,
// what is drawn meanwhile included, so no answer can meet a newer selection or a newer edit. Work asked for while another
// runs (the tab opened again) is not started.
export function oneAtATime(tab: HTMLFieldSetElement): (work: () => Promise<void>) => Promise<void> {
    return async work => {
        if (tab.disabled)
            return;

        const focused = document.activeElement;
        tab.disabled = true;
        tab.setAttribute('aria-busy', 'true');

        try {
            await work();
        }
        finally {
            tab.disabled = false;
            tab.removeAttribute('aria-busy');

            // A disabled control loses the focus: it is given back, unless the work or the user moved it on.
            if (focused instanceof HTMLElement && tab.contains(focused) && document.activeElement === document.body)
                focused.focus();
        }
    };
}

// Enables or disables a control the page keeps (not one rendered afresh). Under a whileSaving lock it stays disabled, and
// the lock's end leaves it as asked here.
export function setEnabled(control: Lockable, enabled: boolean): void {
    if (control.hasAttribute(Locked) || (control.disabled && enabled && control.closest('[aria-busy="true"]'))) {
        control.toggleAttribute(Locked, enabled);
        control.disabled = true;
        return;
    }

    control.disabled = !enabled;
}

export function setText(node: Node, text: string | null | undefined): void {
    node.textContent = text ?? '';
}

export function clear(node: Element): void {
    node.replaceChildren();
}

export function show(node: Element, visible: boolean): void {
    node.classList.toggle('d-none', !visible);
}

export function cell(text: string | null | undefined, className?: string): HTMLTableCellElement {
    return el('td', { className, text: text ?? '' });
}

export function button(text: string, className: string, onClick: () => void, title?: string): HTMLButtonElement {
    const node = el('button', { className, text, attrs: { type: 'button' } });

    if (title)
        node.title = title;

    node.addEventListener('click', onClick);

    return node;
}

export function time(value: string | null | undefined): string {
    if (!value)
        return '';

    const date = new Date(value);

    return isNaN(date.getTime()) ? value : date.toLocaleString();
}

// A row of one cell across the table: an empty state or a note.
export function noteRow(text: string, columns: number): HTMLTableRowElement {
    return el('tr', {}, el('td', { className: 'text-muted small', text, attrs: { colspan: String(columns) } }));
}
