// The card "Hosts that ship this product's logs" of the tab "Logs of a product" (#2118 part 6d): one row per host with its
// state, what it means in the server's plain words, and when its agent last reported. A host served by another product's
// agent looks like any other: the server sends nothing of that product. Host names come from outside: text only.

import { failed, get, ProductHosts, ShippingHost } from './api';
import { append, byId, clear, el, noteRow, show, time } from './dom';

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

// Reads and draws the card of the product; `isShown` says whether it is still the one on the page when the answer comes.
export async function loadShippingHosts(productId: string, isShown: () => boolean): Promise<void> {
    const body = byId('plModHosts');
    const none = byId('plModNoHosts');
    const table = byId('plModHostsTable');

    clear(body);
    show(none, false);
    show(table, true);
    body.appendChild(noteRow('Loading…', 4));

    const result = await get<ProductHosts>('Hosts', { productId });

    if (!isShown())
        return;

    clear(body);

    if (failed(result)) {
        body.appendChild(noteRow(result.message, 4));
        return;
    }

    const hosts = result.data.shippingHosts ?? [];

    for (const host of hosts)
        body.appendChild(row(host));

    show(table, hosts.length > 0);
    show(none, hosts.length === 0);
}
