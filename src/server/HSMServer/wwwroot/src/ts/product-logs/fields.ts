// Form fields of the product logs page (#2043): a label and a control that carries the 422 key of its member
// (data-error-key), so a refusal of the server lands on it. Values typed here are data: they go into the draft as text and
// are shown back through `value`, never as markup.
//
// A number field takes whole numbers only. Anything else (1.5, 2e3, a word) marks the field is-invalid and leaves the draft
// as it was, so nothing the administrator did not type is saved; a save refuses to send while such a mark is on the page.

import { el, show } from './dom';

export interface FieldOptions {
    id: string;
    label: string;
    errorKey: string;
    column?: string;
    placeholder?: string;
    rows?: number;
    title?: string;
}

const LocalInvalid = 'data-local-invalid';

function column(options: FieldOptions, control: HTMLElement, labelFirst = true): HTMLElement {
    const box = el('div', { className: options.column ?? 'col-md-4' });
    const label = el('label', { className: 'form-label small mb-0', text: options.label, attrs: { for: options.id } });

    if (options.title)
        label.title = options.title;

    if (labelFirst)
        box.appendChild(label);

    box.appendChild(control);

    if (!labelFirst)
        box.appendChild(label);

    return box;
}

function attrs(options: FieldOptions, extra: Record<string, string> = {}): Record<string, string> {
    const result: Record<string, string> = { id: options.id, 'data-error-key': options.errorKey, autocomplete: 'off', ...extra };

    if (options.placeholder)
        result.placeholder = options.placeholder;

    return result;
}

export function textField(options: FieldOptions, value: unknown, onChange: (value: string | null) => void, multiline = false): HTMLElement {
    const control = multiline
        ? el('textarea', { className: 'form-control form-control-sm font-monospace', attrs: attrs(options, { rows: String(options.rows ?? 2), spellcheck: 'false' }) })
        : el('input', { className: 'form-control form-control-sm', attrs: attrs(options, { type: 'text' }) });

    control.value = value === null || value === undefined ? '' : String(value);
    control.addEventListener('input', () => onChange(control.value.trim() === '' ? null : control.value));

    return column(options, control);
}

// One item per line; empty lines are dropped and an empty list is null.
export function listField(options: FieldOptions, value: unknown, onChange: (value: string[] | null) => void): HTMLElement {
    const area = el('textarea', { className: 'form-control form-control-sm', attrs: attrs(options, { rows: String(options.rows ?? 2) }) });

    area.value = Array.isArray(value) ? value.map(v => String(v)).join('\n') : '';
    area.addEventListener('input', () => onChange(linesOf(area.value)));

    return column(options, area);
}

export function linesOf(text: string): string[] | null {
    const lines = text.split('\n').map(line => line.trim()).filter(line => line.length > 0);

    return lines.length > 0 ? lines : null;
}

// A whole number, or null when empty. Not a whole number: the field is marked and the draft keeps its value.
export function intField(options: FieldOptions, value: unknown, onChange: (value: number | null) => void): HTMLElement {
    const input = el('input', { className: 'form-control form-control-sm', attrs: attrs(options, { type: 'number', step: '1', inputmode: 'numeric' }) });

    input.value = value === null || value === undefined ? '' : String(value);
    input.addEventListener('input', () => {
        const parsed = parseInteger(input.value, input.validity.badInput);

        if (parsed === undefined)
            return markLocal(input, 'A whole number.');

        unmarkLocal(input);
        onChange(parsed);
    });

    return column(options, input);
}

// One whole number per line (FIX tags). Any line that is not one: the field is marked and the draft keeps its value.
export function intListField(options: FieldOptions, value: unknown, onChange: (value: number[] | null) => void): HTMLElement {
    const area = el('textarea', { className: 'form-control form-control-sm', attrs: attrs(options, { rows: String(options.rows ?? 2) }) });

    area.value = Array.isArray(value) ? value.map(v => String(v)).join('\n') : '';
    area.addEventListener('input', () => {
        const lines = linesOf(area.value) ?? [];
        const numbers = lines.map(line => parseInteger(line, false));

        if (numbers.some(n => n === undefined || n === null))
            return markLocal(area, 'Whole numbers, one per line.');

        unmarkLocal(area);
        onChange(numbers.length > 0 ? numbers as number[] : null);
    });

    return column(options, area);
}

// A finite number (an alert's target). Empty is not a number either: the member has no "none".
export function numberField(options: FieldOptions, value: unknown, onChange: (value: number) => void): HTMLElement {
    const input = el('input', { className: 'form-control form-control-sm', attrs: attrs(options, { type: 'number', step: 'any' }) });

    input.value = value === null || value === undefined ? '' : String(value);
    input.addEventListener('input', () => {
        const text = input.value.trim();

        if (input.validity.badInput || text === '' || !Number.isFinite(Number(text)))
            return markLocal(input, 'A number.');

        unmarkLocal(input);
        onChange(Number(text));
    });

    return column(options, input);
}

// A lookup table, one key=value per line (split at the first '='); empty is null. A line without '=': marked, draft kept.
export function tableField(options: FieldOptions, value: unknown, onChange: (value: Record<string, string> | null) => void): HTMLElement {
    const area = el('textarea', { className: 'form-control form-control-sm font-monospace', attrs: attrs(options, { rows: String(options.rows ?? 3), spellcheck: 'false' }) });

    area.value = value && typeof value === 'object'
        ? Object.entries(value as Record<string, unknown>).map(([key, v]) => `${key}=${String(v)}`).join('\n')
        : '';

    area.addEventListener('input', () => {
        const lines = area.value.split('\n').filter(line => line.trim().length > 0);

        if (lines.some(line => !line.includes('=')))
            return markLocal(area, 'One key=value per line.');

        unmarkLocal(area);

        const table: Record<string, string> = {};

        for (const line of lines) {
            const at = line.indexOf('=');
            table[line.slice(0, at).trim()] = line.slice(at + 1).trim();
        }

        onChange(lines.length > 0 ? table : null);
    });

    return column(options, area);
}

export function selectField(options: FieldOptions, choices: [value: string, text: string][], value: unknown, onChange: (value: string) => void): HTMLElement {
    const select = el('select', { className: 'form-select form-select-sm', attrs: { id: options.id, 'data-error-key': options.errorKey } });
    const current = value === null || value === undefined ? '' : String(value);

    // A value the page does not offer (from the server or JSON) stays selectable, so showing it changes nothing.
    if (!choices.some(([choice]) => choice === current))
        choices = [...choices, [current, current === '' ? '(none)' : current]];

    for (const [choice, text] of choices) {
        const option = el('option', { text, attrs: { value: choice } });
        option.selected = choice === current;
        select.appendChild(option);
    }

    select.addEventListener('change', () => onChange(select.value));

    return column(options, select);
}

export function checkField(options: FieldOptions, checked: boolean, onChange: (checked: boolean) => void): HTMLElement {
    const input = el('input', { className: 'form-check-input', attrs: { type: 'checkbox', id: options.id, 'data-error-key': options.errorKey } });

    input.checked = checked;
    input.addEventListener('change', () => onChange(input.checked));

    const box = el('div', { className: options.column ?? 'col-md-4' },
        el('div', { className: 'form-check mt-4' }, input, el('label', { className: 'form-check-label small', text: options.label, attrs: { for: options.id } })));

    return box;
}

// undefined: not a whole number. null: empty. badInput: the browser could not read the number field (its value is then '').
export function parseInteger(text: string, badInput: boolean): number | null | undefined {
    const trimmed = text.trim();

    if (badInput)
        return undefined;

    if (trimmed === '')
        return null;

    if (!/^[+-]?\d+$/.test(trimmed))
        return undefined;

    const value = Number(trimmed);

    return Number.isSafeInteger(value) ? value : undefined;
}

function markLocal(control: HTMLElement, message: string): void {
    control.classList.add('is-invalid');
    control.setAttribute(LocalInvalid, '');

    let feedback = control.nextElementSibling as HTMLElement | null;

    if (!feedback || !feedback.hasAttribute(LocalInvalid)) {
        feedback = el('div', { className: 'invalid-feedback d-block', attrs: { [LocalInvalid]: '' } });
        control.insertAdjacentElement('afterend', feedback);
    }

    feedback.textContent = message;
    show(feedback, true);
}

function unmarkLocal(control: HTMLElement): void {
    if (!control.hasAttribute(LocalInvalid))
        return;

    control.classList.remove('is-invalid');
    control.removeAttribute(LocalInvalid);

    const feedback = control.nextElementSibling;

    if (feedback && feedback.hasAttribute(LocalInvalid))
        feedback.remove();
}

// A field of the scope holds what the page refused to put into the draft.
export function hasLocalErrors(scope: HTMLElement | HTMLElement[]): boolean {
    return (Array.isArray(scope) ? scope : [scope]).some(node => node.querySelector(`[${LocalInvalid}].is-invalid`) !== null);
}
