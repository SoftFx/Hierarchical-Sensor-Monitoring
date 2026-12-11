// The log-based sensors of a product type on the Product types tab (#2043): a whole-list write with its own revision. The
// store checks every query once on a save (the dry run): a query it refuses is a 422 on the field, one it could not check
// in time is saved and named in `unchecked`. Names and filters are data.

import { SensorDefinition } from './api';
import { append, el } from './dom';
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

const Groups: [string, string][] = [['stream', 'per stream (module and kind)'], ['product', 'per product']];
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
