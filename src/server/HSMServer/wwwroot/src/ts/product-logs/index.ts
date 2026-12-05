// The product logs administration page (#2043): reads the page's JSON block, starts its tabs and keeps the address in
// step with the open tab and product, so ?tab=products&product=<id> and ?tab=names deep-link. Runs only on that page.

import { PageData } from './api';
import { byId } from './dom';
import { initNames, NamesTab } from './names';
import { initProducts } from './products';

function start(): void {
    if (!document.getElementById('productLogsPage'))
        return;

    // A JSON block, never markup: its text is parsed as data.
    const data = JSON.parse(byId('productLogsData').textContent || '{}') as PageData;
    const banner = byId('plBanner');
    let currentTab = data.tab || 'products';
    let currentProduct: string | null = data.productId ?? null;

    function syncAddress(): void {
        const query = [`tab=${encodeURIComponent(currentTab)}`];

        if (currentTab === 'products' && currentProduct)
            query.push(`product=${encodeURIComponent(currentProduct)}`);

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

    document.querySelectorAll<HTMLElement>('#plTabs [data-pl-tab]').forEach(trigger =>
        trigger.addEventListener('shown.bs.tab', () => {
            currentTab = trigger.dataset.plTab ?? 'products';
            syncAddress();

            if (currentTab === 'names')
                void names.load();
        }));

    if (currentTab === 'names')
        void names.load();

    syncAddress();
}

if (document.readyState === 'loading')
    document.addEventListener('DOMContentLoaded', start);
else
    start();
