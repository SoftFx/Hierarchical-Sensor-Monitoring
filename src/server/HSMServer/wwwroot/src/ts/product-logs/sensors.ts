// The log-based sensors and the saved queries of a product type on the Product types tab (#2043). Each is a whole-list write
// with its own revision; the store checks every query once on a save (the dry run): a query it refuses is a 422 on the
// field, one it could not check in time is saved and named in `unchecked`. Names, filters and query text are data.

import { ProductQueryLinks, SavedQuery, SensorDefinition } from './api';
import { append, cell, el, logsUiLink, noteRow } from './dom';
import { checkField, intField, numberField, selectField, textField } from './fields';
import { itemButtons, ListOptions, withoutEmpty } from './lists';

const Stats: [string, string][] = [
    ['count', 'count (lines)'],
    ['sum', 'sum'],
    ['min', 'min'],
    ['max', 'max'],
    ['avg', 'avg'],
    ['rate', 'rate (per second)'],
];

const Groups: [string, string][] = [['stream', 'per stream (application and log)'], ['product', 'per product']];
const Operations: [string, string][] = [['>', '>'], ['>=', '>='], ['<', '<'], ['<=', '<='], ['=', '='], ['!=', '!=']];


// === Log-based sensors ===

export function newSensor(): SensorDefinition {
    return { name: '', filter: '', stat: 'count', group: 'stream', periodMinutes: 5 };
}

export function renderSensors(list: HTMLElement, sensors: SensorDefinition[], options: ListOptions): void {
    list.replaceChildren();

    if (sensors.length === 0)
        list.appendChild(el('p', { className: 'text-muted small mb-2', text: 'No sensors from logs.' }));

    sensors.forEach((sensor, index) => list.appendChild(sensorCard(sensors, sensor, index, options)));
}

function sensorCard(sensors: SensorDefinition[], sensor: SensorDefinition, index: number, options: ListOptions): HTMLElement {
    const key = `sensors[${index}]`;
    const id = (member: string) => `${options.idPrefix}${index}_${member}`;
    const set = (member: string) => (value: unknown) => {
        sensor[member] = value;
        options.onChange();
    };

    const card = el('div', { className: 'border rounded p-2 mb-2', attrs: { 'data-error-key': key } });
    const header = el('div', { className: 'd-flex align-items-center gap-2 mb-2' },
        el('span', { className: 'small fw-medium text-break', text: sensor.name ? sensor.name : `Sensor ${index + 1}` }),
        itemButtons(sensors, index, options, 'sensor'));

    const grid = el('div', { className: 'row g-2' },
        textField({ id: id('name'), label: 'Name (the last part of its path)', errorKey: `${key}.name`, column: 'col-md-4' }, sensor.name, set('name')),
        textField({ id: id('id'), label: 'Id', errorKey: `${key}.id`, column: 'col-md-3', placeholder: 'given by the server' }, sensor.id, set('id')),
        textField({ id: id('unit'), label: 'Unit', errorKey: `${key}.unit`, column: 'col-md-2', placeholder: 'Count' }, sensor.unit, set('unit')),
        selectField({ id: id('group'), label: 'Posted', errorKey: `${key}.group`, column: 'col-md-3' }, Groups, sensor.group ?? 'stream', set('group')),
        textField({ id: id('filter'), label: 'LogsQL filter (no pipe; empty: every line)', errorKey: `${key}.filter`, column: 'col-12' }, sensor.filter, set('filter'), true),
        selectField({ id: id('stat'), label: 'Statistic', errorKey: `${key}.stat`, column: 'col-md-3' }, Stats, sensor.stat, set('stat')),
        textField({ id: id('field'), label: 'Of the field (not for count)', errorKey: `${key}.field`, column: 'col-md-3' }, sensor.field, set('field')),
        intField({ id: id('periodMinutes'), label: 'Period, minutes (1 to 60)', errorKey: `${key}.periodMinutes`, column: 'col-md-3' }, sensor.periodMinutes, set('periodMinutes')),
        intField({ id: id('windowMinutes'), label: 'Window, minutes (empty: the period)', errorKey: `${key}.windowMinutes`, column: 'col-md-3' }, sensor.windowMinutes, set('windowMinutes')),
        textField({ id: id('description'), label: 'Description', errorKey: `${key}.description`, column: 'col-12' }, sensor.description, set('description')));

    const alert = el('div', { className: 'row g-2', attrs: { 'data-error-key': `${key}.alert` } },
        checkField({ id: id('alertOn'), label: 'Error status when the value is', errorKey: `${key}.alert`, column: 'col-md-4' }, !!sensor.alert, on => {
            sensor.alert = on ? { operation: '>', target: 0 } : null;
            options.onChange();
            options.rerender();
        }));

    if (sensor.alert) {
        const condition = sensor.alert;

        alert.appendChild(selectField({ id: id('alertOperation'), label: 'Operation', errorKey: `${key}.alert`, column: 'col-md-2' }, Operations, condition.operation, value => {
            condition.operation = value;
            options.onChange();
        }));
        alert.appendChild(numberField({ id: id('alertTarget'), label: 'Target', errorKey: `${key}.alert`, column: 'col-md-3' }, condition.target, value => {
            condition.target = value;
            options.onChange();
        }));
    }

    append(card, header, grid, alert);

    return card;
}

// A sensor as sent: an empty member is absent (a missing period is then the server's 422 on its field, not a 400).
export function sensorsForWrite(sensors: SensorDefinition[]): SensorDefinition[] {
    return sensors.map(sensor => withoutEmpty(sensor));
}


// === Saved queries ===

export function newQuery(): SavedQuery {
    return { name: '', query: '', language: 'logsql' };
}

export function renderQueries(list: HTMLElement, queries: SavedQuery[], options: ListOptions): void {
    list.replaceChildren();

    if (queries.length === 0)
        list.appendChild(el('p', { className: 'text-muted small mb-2', text: 'No saved queries.' }));

    queries.forEach((query, index) => {
        const key = `queries[${index}]`;
        const id = (member: string) => `${options.idPrefix}${index}_${member}`;
        const set = (member: string) => (value: unknown) => {
            query[member] = value;
            options.onChange();
        };

        const card = el('div', { className: 'border rounded p-2 mb-2', attrs: { 'data-error-key': key } });

        append(card,
            el('div', { className: 'd-flex align-items-center gap-2 mb-2' },
                el('span', { className: 'small fw-medium text-break', text: query.name ? query.name : `Query ${index + 1}` }),
                itemButtons(queries, index, options, 'query')),
            el('div', { className: 'row g-2' },
                textField({ id: id('name'), label: 'Name', errorKey: `${key}.name`, column: 'col-md-5' }, query.name, set('name')),
                textField({ id: id('id'), label: 'Id', errorKey: `${key}.id`, column: 'col-md-3', placeholder: 'given by the server' }, query.id, set('id')),
                textField({ id: id('language'), label: 'Language', errorKey: `${key}.language`, column: 'col-md-2', placeholder: 'logsql' }, query.language, set('language')),
                textField({ id: id('query'), label: 'LogsQL query (pipes allowed; the time range is the reader\'s)', errorKey: `${key}.query`, column: 'col-12', rows: 3 },
                    query.query, set('query'), true),
                textField({ id: id('description'), label: 'Description', errorKey: `${key}.description`, column: 'col-12' }, query.description, set('description'))));

        list.appendChild(card);
    });
}

export function queriesForWrite(queries: SavedQuery[]): SavedQuery[] {
    return queries.map(query => withoutEmpty(query));
}

// The links of each saved query for one product of the type: per store, the query limited to the product (or as written),
// and vmui through HSM's read gate when the store is the bundled one.
export function renderQueryLinks(body: HTMLElement, links: ProductQueryLinks): void {
    body.replaceChildren();

    for (const query of links.queries) {
        if (query.links.length === 0) {
            body.appendChild(el('tr', {}, cell(query.name, 'text-break'), el('td', { className: 'text-muted small', text: 'No store: nothing to open.', attrs: { colspan: '4' } })));
            continue;
        }

        for (const link of query.links) {
            const open = logsUiLink(link.path, 'Open in vmui');
            const scope = link.scope === 'product'
                ? el('span', { className: 'badge text-bg-success', text: 'product', attrs: { title: 'The query reads only this product\'s lines.' } })
                : el('span', { className: 'badge text-bg-warning', text: 'type', attrs: { title: 'The query could not be limited to the product: its results can hold other products\' lines.' } });

            body.appendChild(el('tr', {},
                cell(query.name, 'text-break'),
                cell(`${link.class} (${link.tenant})`),
                el('td', {}, scope),
                el('td', { className: 'text-break' }, el('code', { text: link.query })),
                el('td', { className: 'text-nowrap' }, open ?? el('span', { className: 'text-muted small', text: 'read at the store\'s own address' }))));
        }
    }

    if (body.childElementCount === 0)
        body.appendChild(noteRow('The type has no saved queries.', 5));
}
