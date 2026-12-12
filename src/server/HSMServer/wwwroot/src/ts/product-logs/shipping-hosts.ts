// The card "Hosts that ship this product's logs" of the tab "Logs of a product" (#2118 part 6d): one row per host with its
// state, what it means in the server's plain words, and when its agent last reported. A host served by another product's
// agent looks like any other: the server sends nothing of that product. Host names come from outside: text only.
// Under it, folded behind a small muted toggle, the details of the product's own hosts the Products tab shows (#2118: kept within reach while that
// tab is hidden): each platform's configuration with the sources it leaves out, and each host's version, problem and the
// state of each source it reads.

import { failed, get, ProductHosts, ShippingHost } from './api';
import { append, byId, cell, clear, el, noteRow, show, time } from './dom';

const States: Record<string, [string, string]> = {
    applied: ['Applied', 'bg-success'],
    refused: ['Refused', 'bg-danger'],
    waiting: ['Waiting', 'bg-info text-dark'],
};

const Units: [string, number][] = [['day', 86400], ['hour', 3600], ['minute', 60]];

// "3 hours", counted down to the unit; under a minute: null.
function duration(from: string): string | null {
    const seconds = (Date.now() - new Date(from).getTime()) / 1000;
    const unit = Units.find(([, length]) => seconds >= length);

    if (!unit)
        return null;

    const count = Math.floor(seconds / unit[1]);

    return `${count} ${unit[0]}${count === 1 ? '' : 's'}`;
}

function row(host: ShippingHost): HTMLTableRowElement {
    const [name, color] = States[host.state] ?? [host.state, 'bg-secondary'];
    const ago = host.lastReport && duration(host.lastReport);
    const reported = el('td', { className: 'text-nowrap', attrs: { title: time(host.lastReport) } });

    if (host.silent)
        append(reported, el('span', { className: 'badge bg-warning text-dark', text: ago ? `Silent for ${ago}` : 'Never reported' }),
            el('div', { className: 'small text-muted', text: 'The agent or the host may be off.' }));
    else
        append(reported, ago ? `${ago} ago` : 'just now');

    return el('tr', { attrs: { 'data-pl-shipping-host': host.host ?? '' } },
        host.host ? el('td', { className: 'text-break', text: host.host })
            : el('td', { className: 'text-muted', text: 'Unnamed host', attrs: { title: 'The agent on it does not say its host name.' } }),
        el('td', {}, el('span', { className: `badge ${color}`, text: name })),
        el('td', { className: 'small', text: host.text }),
        reported);
}

// A list folded into a count, the whole list in its title (#2118: the details stay compact).
function counted(items: string[], word: string): HTMLElement | null {
    if (items.length === 0)
        return null;

    return el('span', { className: 'pl-counted', text: `${items.length} ${word}`, attrs: { title: items.join('\n'), tabindex: '0' } });
}

// The product's own hosts as the Products tab shows them, compact: a line per platform (its skipped sources as a count with
// the list in its title), then a small table of the hosts (the sources each reads: the count of ok ones, the others named).
function details(hosts: ProductHosts): HTMLElement[] {
    const platforms = (hosts.platforms ?? []).map(platform => {
        const skipped = platform.sources.filter(s => s.skipped).map(s => `${s.sourceId}: ${s.skipped}`);

        return el('div', { className: 'mb-1 text-break', attrs: { 'data-pl-host-platform': platform.platform } },
            el('span', { className: 'fw-medium', text: platform.platform }), ': ',
            platform.reason ? `${platform.state}: ${platform.reason}` : platform.state,
            platform.version ? ` \u00b7 version ${platform.version}` : '',
            skipped.length > 0 ? ' \u00b7 ' : '', counted(skipped, 'skipped'));
    });

    const own = hosts.hosts ?? [];
    const table = own.length === 0 ? el('div', { className: 'text-body-secondary', text: 'No agent of this product has reported yet.' })
        : el('table', { className: 'table table-sm mb-0 mt-1 pl-table pl-table-compact' },
            el('thead', {}, el('tr', {}, ...['Host', 'Platform', 'Version', 'Applied', 'Problem', 'Sources'].map(h => el('th', { text: h })))),
            el('tbody', {}, ...own.map(host => {
                const ok = host.sources.filter(s => s.state === 'ok').map(s => s.sourceId ?? s.componentId ?? '');
                const notOk = host.sources.filter(s => s.state !== 'ok');

                return el('tr', { attrs: { 'data-pl-host-detail': host.name ?? host.host } },
                    cell(host.name ?? host.host, 'text-break'),
                    cell(host.platform ?? 'unknown'),
                    cell([host.version, host.current ? 'current' : 'not current'].filter(Boolean).join(', ')),
                    cell(host.applied ? 'yes' : 'no'),
                    cell(host.problem ?? '', 'text-break'),
                    el('td', {}, counted(ok, 'ok'),
                        ...notOk.map(source => el('div', { className: 'text-break', text: [source.sourceId ?? source.componentId, source.state, source.detail].filter(Boolean).join(': ') }))));
            })));

    return [...platforms, table];
}

// Reads and draws the card of the product; `isShown` says whether it is still the one on the page when the answer comes.
// Gives the answer (null when it failed) for the states of the product's sources.
export async function loadShippingHosts(productId: string, isShown: () => boolean): Promise<ProductHosts | null> {
    const body = byId('plModHosts');
    const none = byId('plModNoHosts');
    const table = byId('plModHostsTable');
    const folded = byId('plModHostDetails');
    const foldedBody = byId('plModHostDetailsBody');

    clear(body);
    clear(foldedBody);
    show(folded, false);
    show(none, false);
    show(table, true);
    body.appendChild(noteRow('Loading…', 4));

    const result = await get<ProductHosts>('Hosts', { productId });

    if (!isShown())
        return failed(result) ? null : result.data;

    clear(body);

    if (failed(result)) {
        body.appendChild(noteRow(result.message, 4));
        return null;
    }

    const hosts = result.data.shippingHosts ?? [];

    for (const host of hosts)
        body.appendChild(row(host));

    show(table, hosts.length > 0);
    show(none, hosts.length === 0);

    append(foldedBody, ...details(result.data));
    show(folded, (result.data.hosts ?? []).length > 0 || (result.data.platforms ?? []).length > 0);

    return result.data;
}
