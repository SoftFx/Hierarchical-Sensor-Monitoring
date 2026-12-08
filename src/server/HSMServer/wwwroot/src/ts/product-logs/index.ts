// The product logs administration page (#2043; the tabs modules and kinds are the simple path of #2118): reads the page's JSON block, starts its tabs and keeps the address in
// step with the open tab, product, type and section, so ?tab=products&product=<id>, ?tab=names and
// ?tab=types&type=<name>&section=rules|sources|masking|sensors|queries, ?tab=store and
// ?tab=hosts&product=<id>&platform=<p>&state=<s> and ?tab=deletion deep-link. Runs only on that page.

import { PageData } from './api';
import { byId } from './dom';
import { HostsTab, initHosts } from './hosts';
import { initNames, NamesTab } from './names';
import { initProducts } from './products';
import { initDeletion } from './deletion';
import { initModuleLogs } from './module-logs';
import { initStore } from './store';
import { initTypes, TypesTab } from './types';

function start(): void {
    if (!document.getElementById('productLogsPage'))
        return;

    // A JSON block, never markup: its text is parsed as data.
    const data = JSON.parse(byId('productLogsData').textContent || '{}') as PageData;
    const banner = byId('plBanner');
    let currentTab = data.tab || 'products';
    let currentProduct: string | null = data.productId ?? null;
    let types: TypesTab | null = null;
    let hosts: HostsTab | null = null;

    function syncAddress(): void {
        const query = [`tab=${encodeURIComponent(currentTab)}`];

        if (currentTab === 'products' && currentProduct)
            query.push(`product=${encodeURIComponent(currentProduct)}`);

        if (currentTab === 'types' && types) {
            const { type, section } = types.current();

            if (type)
                query.push(`type=${encodeURIComponent(type)}`, `section=${encodeURIComponent(section)}`);
        }

        if (currentTab === 'hosts' && hosts) {
            const { productId, platform, state } = hosts.filters();

            if (productId)
                query.push(`product=${encodeURIComponent(productId)}`);

            if (platform)
                query.push(`platform=${encodeURIComponent(platform)}`);

            if (state)
                query.push(`state=${encodeURIComponent(state)}`);
        }

        window.history.replaceState(null, '', `/ProductLogs?${query.join('&')}`);
    }

    function showTab(tab: string): void {
        const trigger = document.querySelector<HTMLElement>(`#plTabs [data-pl-tab="${tab}"]`);
        const bootstrap = (window as any).bootstrap;

        if (trigger && bootstrap?.Tab)
            bootstrap.Tab.getOrCreateInstance(trigger).show();
    }

    const products = initProducts(data, banner, productId => {
        currentProduct = productId;
        syncAddress();
    });

    // Read again each time the tab opens: names change on the Products tab and in the store.
    const names: NamesTab = initNames(products, productId => {
        showTab('products');
        products.select(productId);
    });

    types = initTypes(data, products, syncAddress);

    const openProduct = (productId: string): void => {
        showTab('products');
        products.select(productId);
    };

    // Read each time the tab opens; the volumes only when asked on the tab.
    const store = initStore(openProduct);
    hosts = initHosts(data, products, openProduct, syncAddress);
    const deletion = initDeletion(products);
    const moduleLogs = initModuleLogs(data);

    function opened(tab: string): void {
        if (tab === 'modules')
            void moduleLogs.loadProduct();

        if (tab === 'kinds')
            void moduleLogs.loadType();

        if (tab === 'names')
            void names.load();

        if (tab === 'types')
            void types.load();

        if (tab === 'store')
            void store.load();

        if (tab === 'deletion')
            void deletion.load();

        if (tab === 'hosts')
            void hosts.load();
    }

    document.querySelectorAll<HTMLElement>('#plTabs [data-pl-tab]').forEach(trigger =>
        trigger.addEventListener('shown.bs.tab', () => {
            currentTab = trigger.dataset.plTab ?? 'products';
            syncAddress();
            opened(currentTab);
        }));

    opened(currentTab);
    syncAddress();
}

if (document.readyState === 'loading')
    document.addEventListener('DOMContentLoaded', start);
else
    start();
