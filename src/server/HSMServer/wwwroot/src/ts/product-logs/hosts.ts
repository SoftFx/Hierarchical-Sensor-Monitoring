// The Hosts tab of the product logs page (#2043, step 8.6): the health of every host that reports its log configuration,
// across products and platforms, filtered by product, platform and state, a page at a time. Host names, problems, the
// sources a host reports in another state than ok (#2101: error when Vector does not read a source or one of its
// containers), the host's line about its local Vector folder (#2118 part 8) and the reasons a source was skipped come
// from the hosts: they are shown as text only.

import * as api from './api';
import { LogHostsItem, LogHostsList, PageData } from './api';
import { byId, cell, clear, el, link, noteRow, setEnabled, setText, time } from './dom';
import { showBanner } from './errors';
import { ProductsTab } from './products';

export interface HostsFilters {
    productId: string | null;
    platform: string | null;
    state: string | null;
}

export interface HostsTab {
    load(): Promise<void>;
    filters(): HostsFilters;
}

const PageSize = 100;
const Columns = 8;

const StateLabels: Record<string, string> = {
    current: 'current',
    behind: 'behind: not the current configuration',
    notApplied: 'not applied',
    unknown: 'unknown',
};

export function initHosts(data: PageData, products: ProductsTab, openProduct: (productId: string) => void, changed: () => void): HostsTab {
    const banner = byId('plAllHostsBanner');
    const productPicker = byId<HTMLSelectElement>('plAllHostsProduct');
    const platformPicker = byId<HTMLSelectElement>('plAllHostsPlatform');
    const statePicker = byId<HTMLSelectElement>('plAllHostsState');
    const body = byId('plAllHosts');
    const note = byId('plAllHostsNote');
    const previous = byId<HTMLButtonElement>('plAllHostsPrevious');
    const next = byId<HTMLButtonElement>('plAllHostsNext');
    let offset = 0;
    let wantedProduct: string | null = data.tab === 'hosts' ? data.productId ?? null : null;

    // Loads overlap (a filter changed while a page was loading): only the latest one is rendered.
    let loading = 0;

    platformPicker.value = data.hostPlatform ?? '';
    statePicker.value = data.hostState ?? '';


    function fillProducts(): void {
        const selected = productPicker.value || wantedProduct || '';

        clear(productPicker);
        productPicker.appendChild(el('option', { text: 'All products', attrs: { value: '' } }));

        for (const product of products.products())
            productPicker.appendChild(el('option', { text: product.productName, attrs: { value: product.productId } }));

        productPicker.value = selected;

        // A product the list no longer has is not a filter.
        if (productPicker.value !== selected)
            productPicker.value = '';
    }

    function filters(): HostsFilters {
        return {
            productId: productPicker.value || null,
            platform: platformPicker.value || null,
            state: statePicker.value || null,
        };
    }

    async function load(): Promise<void> {
        const token = ++loading;
        const { productId, platform, state } = filters();
        const result = await api.get<LogHostsList>('AllHosts', { productId, platform, state, offset, limit: PageSize });

        if (token !== loading)
            return;

        clear(body);

        if (api.failed(result)) {
            showBanner(banner, result.message);
            setText(note, '');
            setEnabled(previous, false);
            setEnabled(next, false);
            return;
        }

        showBanner(banner, null);
        render(result.data);
    }

    function render(list: LogHostsList): void {
        for (const host of list.hosts)
            body.appendChild(row(host));

        if (list.hosts.length === 0)
            body.appendChild(noteRow(list.total > 0 ? 'No host on this page.' : 'No host matches the filters.', Columns));

        setText(note, list.total === 0 ? '' : `Hosts ${list.offset + 1}–${list.offset + list.hosts.length} of ${list.total}.`);
        setEnabled(previous, list.offset > 0);
        setEnabled(next, list.offset + list.hosts.length < list.total);
    }

    function row(host: LogHostsItem): HTMLTableRowElement {
        const product = el('td', { className: 'text-break' }, productLink(host.productId, host.productName ?? host.productId));
        const version = el('td', { className: 'small' }, el('div', { text: host.version ?? 'none' }));

        if (host.currentVersion && host.currentVersion !== host.version)
            version.appendChild(el('div', { className: 'text-muted', text: `current: ${host.currentVersion}` }));

        const state = el('td', { className: 'small' },
            el('span', { className: host.state === 'current' ? 'text-success' : 'text-warning', text: StateLabels[host.state] ?? host.state }));

        if (host.status)
            state.appendChild(el('div', { className: 'text-muted', text: host.status }));

        // The host's problem, then each source it reports in another state than ok, with its text.
        const problem = el('td', { className: 'small text-break' });

        if (host.problem)
            problem.appendChild(el('div', { className: 'text-danger', text: host.problem }));

        for (const source of host.sourceProblems ?? []) {
            const text = `${source.sourceId ?? source.componentId}: ${source.state}${source.detail ? ` — ${source.detail}` : ''}`;
            problem.appendChild(el('div', { className: source.state === 'error' ? 'text-danger' : 'text-warning', text }));
        }

        // The host's own Vector configuration beside HSM's (#2118 part 8): one line, as the host sent it.
        if (host.localConfig)
            problem.appendChild(el('div', { className: host.localConfigValid === false ? 'text-danger' : 'text-muted', text: host.localConfig }));

        const skipped = el('td', { className: 'small text-break' });

        for (const source of host.skippedSources)
            skipped.appendChild(el('div', { text: `${source.sourceId}: ${source.reason}` }));

        return el('tr', {},
            cell(host.name ?? host.host, 'text-break'),
            product,
            cell(host.platform ?? 'unknown'),
            version,
            state,
            problem,
            skipped,
            cell(time(host.lastSeen), 'small'));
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

    function filterChanged(): void {
        wantedProduct = productPicker.value || null;
        offset = 0;
        changed();
        void load();
    }

    for (const picker of [productPicker, platformPicker, statePicker])
        picker.addEventListener('change', filterChanged);

    previous.addEventListener('click', () => {
        offset = Math.max(0, offset - PageSize);
        void load();
    });

    next.addEventListener('click', () => {
        offset += PageSize;
        void load();
    });

    byId('plAllHostsRefresh').addEventListener('click', () => void load());
    products.onListChanged(fillProducts);
    fillProducts();

    return { load, filters };
}
