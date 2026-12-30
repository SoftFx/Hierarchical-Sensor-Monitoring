// The Names tab of the product logs page (#2043): every log name, the names deleted products left (released here), and
// the names the store holds that no product has (attached here to a product). Store names are written by whoever holds a
// write login, so they are shown as text and sent back only as a JSON value.

import * as api from './api';
import { LogStore, NameListItem, ProductLogs, ReleasedNames, StoreNames } from './api';
import { button, byId, cell, clear, el, link, noteRow, setText, time } from './dom';
import { reportFailure, showBanner, showSummary } from './errors';
import { ProductsTab } from './products';

export interface NamesTab {
    load(): Promise<void>;
}

export function initNames(products: ProductsTab, openProduct: (productId: string) => void): NamesTab {
    const banner = byId('plNamesBanner');
    const filter = byId<HTMLInputElement>('plNamesFilter');
    let names: NameListItem[] = [];
    let store: StoreNames | null = null;
    let setup: LogStore | null = null;

    // Loads overlap (the tab opened, an attach, a release): only the latest one is rendered.
    let loading = 0;

    async function load(): Promise<void> {
        const token = ++loading;
        const [all, store_, setup_] = await Promise.all(
            [api.get<NameListItem[]>('Names'), api.get<StoreNames>('StoreNames'), api.get<LogStore>('Store')]);
        const problems: string[] = [];

        if (token !== loading)
            return;

        if (!api.failed(all))
            names = all.data;
        else
            problems.push(all.message);

        if (!api.failed(store_))
            store = store_.data;
        else
            problems.push(store_.message);

        // Only the release question reads it, and it says less without it: no banner of its own.
        setup = api.failed(setup_) ? null : setup_.data;

        showBanner(banner, problems.length > 0 ? problems.join(' ') : null);
        render();
    }

    function render(): void {
        renderAll();
        renderOrphaned();
        renderStore();
    }

    function renderAll(): void {
        const body = byId('plAllNames');
        const term = filter.value.trim().toLowerCase();

        clear(body);

        for (const name of names) {
            if (term && !`${name.name} ${name.productName ?? ''}`.toLowerCase().includes(term))
                continue;

            const product = el('td', { className: 'text-break' });

            if (name.orphaned)
                product.appendChild(el('span', { className: 'text-muted', text: `${name.productName ?? name.productId} (deleted)` }));
            else
                product.appendChild(productLink(name.productId, name.productName ?? name.productId));

            body.appendChild(el('tr', {},
                cell(name.name, 'text-break'),
                cell(name.tenant ?? "folder's"),
                product,
                cell(name.origin ?? 'own name')));
        }

        if (body.childElementCount === 0)
            body.appendChild(noteRow(term ? 'No name matches the filter.' : 'No names.', 4));
    }

    function renderOrphaned(): void {
        const body = byId('plOrphanedNames');
        const byProduct = new Map<string, NameListItem[]>();

        clear(body);

        for (const name of names.filter(n => n.orphaned))
            byProduct.set(name.productId, [...(byProduct.get(name.productId) ?? []), name]);

        for (const [productId, items] of byProduct) {
            const summary = el('div', { className: 'alert alert-danger small d-none mb-0 mt-1', attrs: { role: 'alert' } });
            const actions = el('td', { className: 'text-end' },
                button('Release', 'btn btn-sm btn-outline-danger', () => void release(productId, items, summary, actions),
                    'Release every name of the deleted product: another product may take them'),
                summary);

            body.appendChild(el('tr', {},
                cell(items.map(i => i.name).join(', '), 'text-break'),
                cell(items.map(i => i.tenant ?? "folder's").join(', ')),
                cell(items[0].productName ?? productId, 'text-break'),
                actions));
        }

        if (body.childElementCount === 0)
            body.appendChild(noteRow('No deleted product holds a name.', 4));
    }

    // What follows a release. The longest retention is named only when every class's is known. No date: a host may still
    // send lines under the name after the product is deleted, and the retention can be changed, so HSM knows no last day.
    function afterRelease(): string {
        const follows = "The next product that takes a released name can read the old product's log lines until their retention ends.";
        const days = (setup?.classes ?? []).map(c => c.retentionDays);

        if (days.length === 0 || days.some(d => typeof d !== 'number'))
            return follows;

        const longest = Math.ceil(Math.max(...days as number[]));

        return `${follows} The log store is set to keep lines for up to ${longest} ${longest === 1 ? 'day' : 'days'}.`;
    }

    async function release(productId: string, items: NameListItem[], summary: HTMLElement, scope: HTMLElement): Promise<void> {
        if (!window.confirm(`Release ${items.length} name(s) of the deleted product '${items[0].productName ?? productId}'?\n\n${afterRelease()}`))
            return;

        const result = await api.post<ReleasedNames>('ReleaseOrphanedNames', { productId });

        if (api.failed(result))
            return reportFailure(scope, result, summary);

        await load();
        void products.reloadIfSelected(productId);
    }

    function renderStore(): void {
        const body = byId('plStoreNames');
        const note = byId('plStoreNamesNote');

        clear(body);

        if (!store) {
            setText(note, '');
            return;
        }

        if (!store.isConfigured)
            setText(note, 'The log store is not configured.');
        else
            setText(note, store.listedAt ? `Listed ${time(store.listedAt)}.` : 'The store has not been listed yet.');

        for (const name of store.names.filter(n => !n.productId)) {
            const picker = el('select', { className: 'form-select form-select-sm', attrs: { 'aria-label': 'Product', 'data-error-key': 'productId' } });
            picker.appendChild(el('option', { text: 'Choose a product', attrs: { value: '' } }));

            for (const product of products.products())
                picker.appendChild(el('option', { text: product.productName, attrs: { value: product.productId } }));

            const summary = el('div', { className: 'alert alert-danger small d-none mb-0 mt-1', attrs: { role: 'alert' } });
            const actions = el('td', {},
                el('div', { className: 'input-group input-group-sm', attrs: { 'data-error-key': 'name' } },
                    picker,
                    button('Attach', 'btn btn-outline-primary', () => void attach(name.name, name.tenant, picker, summary, actions))),
                summary);

            body.appendChild(el('tr', {},
                cell(name.name, 'text-break'),
                cell(name.tenant),
                cell(String(name.lines)),
                actions));
        }

        if (body.childElementCount === 0)
            body.appendChild(noteRow('Every name in the store belongs to a product.', 4));
    }

    async function attach(name: string, tenant: string, picker: HTMLSelectElement, summary: HTMLElement, scope: HTMLElement): Promise<void> {
        const productId = picker.value;

        if (!productId) {
            showSummary(summary, 'Choose the product to attach the name to.', []);
            return;
        }

        const result = await api.post<ProductLogs>('AddLogName', { productId }, { name, tenant });

        if (api.failed(result))
            return reportFailure(scope, result, summary);

        await load();
        void products.refreshList();

        // The product open on the Products tab shows the name too, and its draft is not made stale by this page's own write.
        void products.reloadIfSelected(productId);
    }

    // A relative link that deep-links the product; a plain click opens it on this page without a reload.
    function productLink(productId: string, text: string): HTMLAnchorElement {
        const anchor = link('/ProductLogs', { tab: 'products', product: productId }, text);

        anchor.addEventListener('click', event => {
            if (event.ctrlKey || event.metaKey || event.shiftKey || event.button !== 0)
                return;

            event.preventDefault();
            openProduct(productId);
        });

        return anchor;
    }

    filter.addEventListener('input', renderAll);
    products.onListChanged(renderStore);

    return { load };
}
