// The Store tab of the product logs page (#2043, step 8.6): each store class with its retention, max disk, the last disk
// sample of its instance and its lines per day with the oldest day kept, and the volumes per name, application and log
// over a window. The volumes are a heavy read of the store, so the page asks for them only when the administrator does.
// Store names, applications and logs are written by whoever holds a write login: they are shown as text only.

import * as api from './api';
import { LogStore, LogVolume, LogVolumes, StoreClass, StoreDisk, StoreHits } from './api';
import { byId, cell, clear, el, link, noteRow, setText, show, time, whileSaving } from './dom';
import { showBanner } from './errors';

export interface StoreTab {
    load(): Promise<void>;
}

const VolumeColumns = 8;

export function initStore(openProduct: (productId: string) => void): StoreTab {
    const banner = byId('plStoreBanner');
    const summary = byId('plStoreSummary');
    const classes = byId('plStoreClasses');
    const volumesForm = byId('plVolumesForm');
    const windowPicker = byId<HTMLSelectElement>('plVolumesWindow');
    const loadVolumesButton = byId<HTMLButtonElement>('plVolumesLoad');
    const volumesFilter = byId<HTMLInputElement>('plVolumesFilter');
    const volumesNote = byId('plVolumesNote');
    const volumesBody = byId('plVolumes');
    let store: LogStore | null = null;
    let volumes: LogVolumes | null = null;

    // Loads overlap (the tab opened twice, a refresh): only the latest one is rendered.
    let loading = 0;
    let loadingVolumes = 0;


    // The settings and disk first (no store query), then the lines per day, which read the store and may take a while.
    async function load(): Promise<void> {
        const token = ++loading;
        const plain = await api.get<LogStore>('Store');

        if (token !== loading)
            return;

        if (api.failed(plain)) {
            showBanner(banner, plain.message);
            return;
        }

        showBanner(banner, null);
        store = plain.data;
        renderStore(true);

        const withHits = await api.get<LogStore>('Store', { hits: true });

        if (token !== loading)
            return;

        if (api.failed(withHits)) {
            showBanner(banner, `The lines per day were not read: ${withHits.message}`);
            renderStore(false);
            return;
        }

        store = withHits.data;
        renderStore(false);
    }

    function renderStore(hitsPending: boolean): void {
        clear(classes);

        if (!store) {
            setText(summary, '');
            return;
        }

        setText(summary, store.mode === 'off'
            ? 'The log store is not configured: nothing is stored or read.'
            : `Mode: ${store.mode}. Logs UI: ${store.readPath}. Default class: ${store.defaultClass ?? 'none'}.`);

        for (const storeClass of store.classes)
            classes.appendChild(el('tr', {},
                cell(storeClass.name, 'text-break'),
                cell(retentionText(storeClass)),
                cell(storeClass.maxDisk ?? 'not set'),
                diskCell(storeClass.disk),
                hitsCell(storeClass.hits, hitsPending)));

        if (classes.childElementCount === 0)
            classes.appendChild(noteRow('The store has no class.', 5));
    }

    async function loadVolumes(): Promise<void> {
        const token = ++loadingVolumes;

        setText(volumesNote, 'Reading the store…');
        show(volumesNote, true);

        const result = await whileSaving(volumesForm, () => api.get<LogVolumes>('Volumes', { window: windowPicker.value }));

        if (token !== loadingVolumes)
            return;

        if (api.failed(result)) {
            volumes = null;
            setText(volumesNote, result.message);
            renderVolumes();
            return;
        }

        volumes = result.data;
        setText(volumesNote, volumesNoteText(volumes));
        renderVolumes();
    }

    function renderVolumes(): void {
        const term = volumesFilter.value.trim().toLowerCase();

        clear(volumesBody);

        if (!volumes)
            return;

        for (const storeClass of volumes.classes) {
            for (const volume of storeClass.volumes) {
                if (term && !`${volume.name} ${volume.application} ${volume.log} ${volume.productName ?? ''}`.toLowerCase().includes(term))
                    continue;

                volumesBody.appendChild(el('tr', {},
                    cell(storeClass.name),
                    cell(volume.tenant),
                    cell(volume.name, 'text-break'),
                    productCell(volume),
                    cell(volume.application, 'text-break'),
                    cell(volume.log, 'text-break'),
                    cell(volume.lines.toLocaleString(), 'text-end'),
                    cell(bytesText(volume.bytes), 'text-end')));
            }
        }

        if (volumesBody.childElementCount === 0)
            volumesBody.appendChild(noteRow(term ? 'No volume matches the filter.' : 'Nothing was stored in the window.', VolumeColumns));
    }

    function productCell(volume: LogVolume): HTMLTableCellElement {
        const node = el('td', { className: 'text-break' });

        if (volume.productId)
            node.appendChild(productLink(volume.productId, volume.productName ?? volume.productId));
        else
            node.appendChild(el('span', { className: 'text-muted', text: 'no product' }));

        return node;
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

    byId('plStoreRefresh').addEventListener('click', () => void load());
    loadVolumesButton.addEventListener('click', () => void loadVolumes());
    volumesFilter.addEventListener('input', renderVolumes);

    return { load };
}

function retentionText(storeClass: StoreClass): string {
    return storeClass.retentionDays === null || storeClass.retentionDays === undefined ? 'not set' : `${storeClass.retentionDays} days`;
}

function diskCell(disk: StoreDisk | null | undefined): HTMLTableCellElement {
    const node = el('td', { className: 'small' });

    if (!disk) {
        node.appendChild(el('span', { className: 'text-muted', text: 'not sampled yet' }));
        return node;
    }

    if (!disk.available) {
        node.appendChild(el('span', { className: 'text-danger', text: `unavailable (${disk.status})` }));
        node.appendChild(el('div', { className: 'text-muted', text: `sampled ${time(disk.sampledAt)}` }));
        return node;
    }

    const parts = [`stored ${bytesText(disk.storedBytes)}`];

    if (disk.freeBytes !== null && disk.totalBytes !== null)
        parts.push(`free ${bytesText(disk.freeBytes)} of ${bytesText(disk.totalBytes)}`);

    node.appendChild(el('div', { text: parts.join(', ') }));

    if (disk.readOnly)
        node.appendChild(el('div', { className: 'text-danger', text: 'read-only: the instance refuses new lines' }));

    node.appendChild(el('div', { className: 'text-muted', text: `sampled ${time(disk.sampledAt)}` }));

    return node;
}

function hitsCell(hits: StoreHits | null | undefined, pending: boolean): HTMLTableCellElement {
    const node = el('td', { className: 'small' });

    if (!hits) {
        node.appendChild(el('span', { className: 'text-muted', text: pending ? 'reading…' : 'not read' }));
        return node;
    }

    if (hits.status === 'off') {
        node.appendChild(el('span', { className: 'text-muted', text: 'not stored' }));
        return node;
    }

    node.appendChild(el('div', { text: hits.oldestDay ? `oldest day kept: ${hits.oldestDay}` : 'no line kept' }));
    node.appendChild(el('div', { text: `${hits.totalLines.toLocaleString()} lines` }));

    if (hits.status !== 'ok')
        node.appendChild(el('div', { className: 'text-danger', text: `${hits.status}: ${hits.failures.join('; ')}` }));

    const days = hits.days.filter(d => d.lines > 0);

    if (days.length > 0) {
        const table = el('table', { className: 'table table-sm mb-0' },
            el('tbody', {}, ...days.slice().reverse().map(d => el('tr', {}, cell(d.day), cell(d.lines.toLocaleString(), 'text-end')))));

        node.appendChild(el('details', {}, el('summary', { text: `lines per day (${days.length})` }), table));
    }

    node.appendChild(el('div', { className: 'text-muted', text: `read ${time(hits.computedAt)}` }));

    return node;
}

function volumesNoteText(volumes: LogVolumes): string {
    if (volumes.mode === 'off')
        return 'The log store is not configured.';

    const lines = [`Window ${volumes.window}.`];

    for (const storeClass of volumes.classes) {
        let text = `${storeClass.name}: ${storeClass.status}, read ${time(storeClass.computedAt)}`;

        if (storeClass.truncated)
            text += ', only the largest volumes are shown';

        if (storeClass.failures.length > 0)
            text += ` (${storeClass.failures.join('; ')})`;

        lines.push(text + '.');
    }

    return lines.join(' ');
}

export function bytesText(bytes: number | null | undefined): string {
    if (bytes === null || bytes === undefined)
        return 'unknown';

    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let value = bytes;
    let unit = 0;

    while (value >= 1024 && unit < units.length - 1) {
        value /= 1024;
        unit++;
    }

    return unit === 0 ? `${value} B` : `${value.toFixed(1)} ${units[unit]}`;
}
