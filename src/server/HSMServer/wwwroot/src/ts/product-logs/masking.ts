// The masking rules editor of the Product types tab (#2043): the masking of all types (its own whole-list write and
// revision) and the masking of one type (part of the type's rules) are both a list of rules of three kinds: FIX tags, JSON
// keys and a regular expression with its replacement. Patterns and replacements are data: shown as values, sent as JSON.

import { MaskingRule } from './api';
import { append, el } from './dom';
import { intListField, listField, selectField, textField } from './fields';
import { itemButtons, ListOptions } from './lists';

export const MaskingKinds: [string, string][] = [
    ['fixTags', 'FIX tags'],
    ['jsonKeys', 'JSON keys'],
    ['regex', 'Regular expression'],
];

// The members of each kind; the others are cleared when the kind changes.
const KindMembers: Record<string, string[]> = {
    fixTags: ['tags'],
    jsonKeys: ['keys'],
    regex: ['pattern', 'replacement'],
};

export function renderMaskingList(list: HTMLElement, rules: MaskingRule[], options: ListOptions, emptyText: string): void {
    list.replaceChildren();

    if (rules.length === 0)
        list.appendChild(el('p', { className: 'text-muted small mb-2', text: emptyText }));

    rules.forEach((rule, index) => list.appendChild(maskingCard(rules, rule, index, options)));
}

export function newMaskingRule(kind: string): MaskingRule {
    return kind === 'regex' ? { kind, pattern: '', replacement: '***' } : { kind };
}

function maskingCard(rules: MaskingRule[], rule: MaskingRule, index: number, options: ListOptions): HTMLElement {
    const key = `${options.keyPrefix}[${index}]`;
    const id = (member: string) => `${options.idPrefix}${index}_${member}`;
    const set = (member: string) => (value: unknown) => {
        rule[member] = value;
        options.onChange();
    };

    const card = el('div', { className: 'border rounded p-2 mb-2', attrs: { 'data-error-key': key } });
    const header = el('div', { className: 'd-flex align-items-center gap-2 mb-2' },
        el('span', { className: 'small fw-medium', text: `Rule ${index + 1}` }),
        itemButtons(rules, index, options, 'masking rule'));

    const grid = el('div', { className: 'row g-2' },
        selectField({ id: id('kind'), label: 'Kind', errorKey: `${key}.kind`, column: 'col-md-3' }, MaskingKinds, rule.kind, kind => {
            for (const member of KindMembers[rule.kind] ?? [])
                rule[member] = null;

            Object.assign(rule, newMaskingRule(kind), { id: rule.id });
            options.onChange();
            options.rerender();
        }),
        textField({ id: id('id'), label: 'Id', errorKey: `${key}.id`, column: 'col-md-3', placeholder: 'given by the server' }, rule.id, set('id')));

    switch (rule.kind) {
        case 'fixTags':
            grid.appendChild(intListField({ id: id('tags'), label: 'Tag numbers, one per line', errorKey: `${key}.tags`, column: 'col-md-6' }, rule.tags, set('tags')));
            break;
        case 'jsonKeys':
            grid.appendChild(listField({ id: id('keys'), label: 'Keys, one per line', errorKey: `${key}.keys`, column: 'col-md-6' }, rule.keys, set('keys')));
            break;
        case 'regex':
            grid.appendChild(textField({ id: id('pattern'), label: 'Pattern', errorKey: `${key}.pattern`, column: 'col-md-8' }, rule.pattern, set('pattern'), true));
            grid.appendChild(textField({ id: id('replacement'), label: 'Replacement', errorKey: `${key}.replacement`, column: 'col-md-4' }, rule.replacement, set('replacement')));
            break;
        default:
            grid.appendChild(el('p', { className: 'col-12 small text-muted mb-0', text: `A rule of kind '${rule.kind}', which this page does not edit: it is sent back as it is.` }));
    }

    append(card, header, grid);

    return card;
}
