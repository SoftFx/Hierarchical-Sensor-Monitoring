// The rules of a product type on the Product types tab (#2043): the parsing rules as a structured step editor, the class
// routes with the default class, and "what is not kept" (the drop steps). All three are parts of one write, the type's rules
// (SetProductTypeRules, with expectedRevision), together with the type's own masking. Rule text, patterns and values are
// data: shown as values, sent as JSON.

import { ClassRoute, ParsingRule, RuleStep } from './api';
import { append, button, cell, el, noteRow } from './dom';
import { listField, selectField, tableField, textField } from './fields';
import { itemButtons, ListOptions } from './lists';

export const StepKinds: [string, string][] = [
    ['parse', 'parse'],
    ['set', 'set'],
    ['rename', 'rename'],
    ['convert', 'convert'],
    ['timestamp', 'timestamp'],
    ['drop', 'drop (do not keep the line)'],
];

const Parsers: [string, string][] = [['regex', 'regex'], ['json', 'json'], ['logfmt', 'logfmt'], ['keyValue', 'keyValue']];
const ConvertTargets: [string, string][] = [['upper', 'upper'], ['lower', 'lower'], ['integer', 'integer'], ['float', 'float'], ['boolean', 'boolean']];

const StepMembers = ['parser', 'field', 'source', 'value', 'pattern', 'format', 'to', 'values', 'table'];

export function newStep(kind: string): RuleStep {
    switch (kind) {
        case 'parse': return { kind, parser: 'regex', pattern: '' };
        case 'drop': return { kind, field: 'message', values: [] };
        default: return { kind };
    }
}

export function newRule(): ParsingRule {
    return { application: '*', log: '*', steps: [newStep('parse')] };
}

// Whether the structured editor shows every member of every step: a step of a kind it does not know, or a member it does
// not show, is edited in the JSON.
export function structuredCovers(rules: ParsingRule[]): boolean {
    const ruleMembers = new Set(['id', 'application', 'log', 'steps']);

    return rules.every(rule => rule && typeof rule === 'object' && Array.isArray(rule.steps)
        && Object.keys(rule).every(member => ruleMembers.has(member))
        && rule.steps.every(step => step && StepKinds.some(([kind]) => kind === step.kind)
            && Object.entries(step).every(([member, value]) => member === 'kind' || StepMembers.includes(member) || value === null)));
}


// === Parsing rules ===

export function renderParsingRules(list: HTMLElement, rules: ParsingRule[], options: ListOptions): void {
    list.replaceChildren();

    if (rules.length === 0)
        list.appendChild(el('p', { className: 'text-muted small mb-2', text: 'No parsing rules: lines are stored as they come, with their message.' }));

    rules.forEach((rule, index) => list.appendChild(ruleCard(rules, rule, index, options)));
}

function ruleCard(rules: ParsingRule[], rule: ParsingRule, index: number, options: ListOptions): HTMLElement {
    const key = `parsingRules[${index}]`;
    const id = (member: string) => `${options.idPrefix}${index}_${member}`;
    const set = (member: string, fallback: string | null = null) => (value: unknown) => {
        rule[member] = value ?? fallback;
        options.onChange();
    };

    const card = el('div', { className: 'border rounded p-2 mb-2', attrs: { 'data-error-key': key } });
    const header = el('div', { className: 'd-flex align-items-center gap-2 mb-2' },
        el('span', { className: 'small fw-medium', text: `Rule ${index + 1}` }),
        itemButtons(rules, index, options, 'rule'));

    const grid = el('div', { className: 'row g-2 mb-2' },
        textField({ id: id('id'), label: 'Id', errorKey: `${key}.id`, column: 'col-md-4', placeholder: 'given by the server' }, rule.id, set('id')),
        textField({ id: id('application'), label: 'Application (glob)', errorKey: `${key}.application`, column: 'col-md-4', placeholder: '*' }, rule.application, set('application', '*')),
        textField({ id: id('log'), label: 'Log (glob)', errorKey: `${key}.log`, column: 'col-md-4', placeholder: '*' }, rule.log, set('log', '*')));

    const steps = el('div', { className: 'ps-2 border-start', attrs: { 'data-error-key': `${key}.steps` } });

    rule.steps = Array.isArray(rule.steps) ? rule.steps : [];
    rule.steps.forEach((step, j) => steps.appendChild(stepRow(rule.steps, step, j, `${key}.steps[${j}]`, `${options.idPrefix}${index}_s${j}_`, options)));

    const newKind = el('select', { className: 'form-select form-select-sm w-auto', attrs: { 'aria-label': 'Kind of the new step', id: `${options.idPrefix}${index}_newStepKind` } });

    for (const [kind, text] of StepKinds)
        newKind.appendChild(el('option', { text, attrs: { value: kind } }));

    const add = el('div', { className: 'd-flex gap-2 mt-1' },
        newKind,
        button('Add step', 'btn btn-sm btn-outline-secondary', () => {
            rule.steps.push(newStep(newKind.value));
            options.onChange();
            options.rerender();
        }));

    append(card, header, grid, el('div', { className: 'small text-muted mb-1', text: 'Steps, in order:' }), steps, add);

    return card;
}

function stepRow(steps: RuleStep[], step: RuleStep, index: number, key: string, idPrefix: string, options: ListOptions): HTMLElement {
    const id = (member: string) => `${idPrefix}${member}`;
    const set = (member: string) => (value: unknown) => {
        step[member] = value;
        options.onChange();
    };
    const text = (member: string, label: string, column = 'col-md-4', placeholder?: string, multiline = false) =>
        textField({ id: id(member), label, errorKey: `${key}.${member}`, column, placeholder }, step[member], set(member), multiline);

    const row = el('div', { className: 'border-bottom pb-2 mb-2', attrs: { 'data-error-key': key } });
    const grid = el('div', { className: 'row g-2' },
        selectField({ id: id('kind'), label: `Step ${index + 1}`, errorKey: `${key}.kind`, column: 'col-md-3' }, StepKinds, step.kind, kind => {
            for (const member of StepMembers)
                delete step[member];

            Object.assign(step, newStep(kind));
            options.onChange();
            options.rerender();
        }));

    switch (step.kind) {
        case 'parse':
            grid.appendChild(selectField({ id: id('parser'), label: 'Parser', errorKey: `${key}.parser`, column: 'col-md-3' }, Parsers, step.parser, parser => {
                step.parser = parser;

                // A pattern belongs to the regex parser only.
                if (parser !== 'regex')
                    step.pattern = null;

                options.onChange();
                options.rerender();
            }));
            grid.appendChild(text('source', 'Reads (empty: the message)', 'col-md-3', 'message'));

            if (step.parser === 'regex' || step.pattern)
                grid.appendChild(text('pattern', 'Pattern, each named group (?P<name>...) a field', 'col-12', undefined, true));
            break;

        case 'set':
            grid.appendChild(text('field', 'Field'));
            grid.appendChild(text('value', 'Value', 'col-md-5'));
            grid.appendChild(text('source', 'Or from the field', 'col-md-4'));
            grid.appendChild(tableField({ id: id('table'), label: 'Lookup table of that field, key=value per line', errorKey: `${key}.table`, column: 'col-md-8' },
                step.table, set('table')));
            break;

        case 'rename':
            grid.appendChild(text('source', 'Field'));
            grid.appendChild(text('field', 'New name'));
            break;

        case 'convert':
            grid.appendChild(text('field', 'Field'));
            grid.appendChild(selectField({ id: id('to'), label: 'To', errorKey: `${key}.to`, column: 'col-md-3' }, ConvertTargets, step.to, set('to')));
            break;

        case 'timestamp':
            grid.appendChild(text('source', 'Field'));
            grid.appendChild(text('format', 'Format (strptime)', 'col-md-5', '%Y-%m-%d %H:%M:%S%.f'));
            break;

        case 'drop':
            grid.appendChild(text('field', 'Field'));
            grid.appendChild(listField({ id: id('values'), label: 'Values, one per line: a line whose field is one of them is not kept', errorKey: `${key}.values`, column: 'col-md-6' },
                step.values, set('values')));
            break;

        default:
            grid.appendChild(el('p', { className: 'col-md-9 small text-muted mb-0', text: `A step of kind '${step.kind}': edit it as JSON.` }));
    }

    append(row, el('div', { className: 'd-flex mb-1' }, itemButtons(steps, index, options, 'step')), grid);

    return row;
}


// === Class routes ===

export interface ClassChoices {
    // The store's classes; empty when the store is off (any class name is then taken as written).
    classes: string[];
    storeDefault: string | null;
}

export function renderRoutes(list: HTMLElement, routes: ClassRoute[], choices: ClassChoices, options: ListOptions): void {
    list.replaceChildren();

    if (routes.length === 0)
        list.appendChild(el('p', { className: 'text-muted small mb-2', text: 'No routes: every line goes to the default class.' }));

    routes.forEach((route, index) => {
        const key = `classRoutes[${index}]`;
        const id = (member: string) => `${options.idPrefix}${index}_${member}`;
        const set = (member: keyof ClassRoute, fallback: string | null = null) => (value: string | null) => {
            route[member] = value ?? fallback;
            options.onChange();
        };

        list.appendChild(el('div', { className: 'row g-2 align-items-end mb-2', attrs: { 'data-error-key': key } },
            textField({ id: id('application'), label: 'Application (glob)', errorKey: `${key}.application`, column: 'col-md-3', placeholder: '*' }, route.application, set('application', '*')),
            textField({ id: id('log'), label: 'Log (glob)', errorKey: `${key}.log`, column: 'col-md-3', placeholder: '*' }, route.log, set('log', '*')),
            classField({ id: id('class'), label: 'Class', errorKey: `${key}.class`, column: 'col-md-3' }, choices, route.class, false, set('class')),
            el('div', { className: 'col-md-3 d-flex' }, itemButtons(routes, index, options, 'route'))));
    });
}

// A class: a select of the store's classes, or a text field while the store is off.
export function classField(fieldOptions: { id: string; label: string; errorKey: string; column: string }, choices: ClassChoices, value: string | null | undefined,
    allowNone: boolean, onChange: (value: string | null) => void): HTMLElement {
    if (choices.classes.length === 0)
        return textField({ ...fieldOptions, placeholder: 'the store is off: a class name' }, value, onChange);

    const list: [string, string][] = choices.classes.map(name => [name, name]);

    if (allowNone)
        list.unshift(['', `(the store's default${choices.storeDefault ? `: ${choices.storeDefault}` : ''})`]);
    else if (!value)
        list.unshift(['', '(choose a class)']);

    return selectField(fieldOptions, list, value ?? '', selected => onChange(selected === '' ? null : selected));
}


// === What is not kept ===

// Every drop step of the rules: lines of these applications and logs whose field holds one of the values are not stored.
export function renderDrops(body: HTMLElement, rules: ParsingRule[], options: ListOptions): void {
    body.replaceChildren();

    rules.forEach((rule, i) => (Array.isArray(rule.steps) ? rule.steps : []).forEach((step, j) => {
        if (step?.kind !== 'drop')
            return;

        const key = `parsingRules[${i}].steps[${j}]`;
        const values = listField({ id: `${options.idPrefix}${i}_${j}_values`, label: 'Values', errorKey: `${key}.values`, column: '' }, step.values, value => {
            step.values = value;
            options.onChange();
        });

        body.appendChild(el('tr', {},
            cell(`${rule.application ?? '*'} / ${rule.log ?? '*'}`, 'text-break'),
            cell(rule.id ? `${rule.id}, step ${j + 1}` : `rule ${i + 1}, step ${j + 1}`, 'text-break small'),
            cell(step.field ?? '', 'text-break'),
            el('td', {}, values),
            el('td', { className: 'text-end' }, button('Keep these lines', 'btn btn-sm btn-outline-danger', () => {
                rule.steps.splice(j, 1);

                // A rule of that one step alone would have no step left: it goes.
                if (rule.steps.length === 0)
                    rules.splice(i, 1);

                options.onChange();
                options.rerender();
            }, 'Remove the drop step'))));
    }));

    if (body.childElementCount === 0)
        body.appendChild(noteRow('Every line is kept.', 5));
}
