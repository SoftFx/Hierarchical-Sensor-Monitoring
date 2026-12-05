// The rules preview of the Product types tab (#2043, step 8.5): what the hosts would make of lines with the draft. The
// lines are pasted (one per row) or the most recent ones of the type's products in the store; the answer is the masked
// message, the fields, the rules that fired and the class of each line, computed by the server (an approximation of
// Vector, which the answer says). Everything in the answer is text from a line or a rule: it is shown through textContent
// only, never parsed as markup, and kept nowhere but on the page.

import { PreviewLine, RulesPreview } from './api';
import { clear, el, setText } from './dom';

export const MaxPreviewLines = 50;

// The pasted rows as lines: each row is a line as typed (spaces kept), empty rows skipped. A browser sends a text area's
// line breaks as LF; a CR left at a row's end is the paste's line break, not the line's. An empty application or log is
// sent as none.
export function pastedLines(text: string, application: string, log: string): { message: string; application: string | null; log: string | null }[] {
    return text.split('\n')
        .map(row => row.endsWith('\r') ? row.slice(0, -1) : row)
        .filter(row => row.length > 0)
        .map(message => ({ message, application: application || null, log: log || null }));
}

export function renderPreview(summary: HTMLElement, out: HTMLElement, preview: RulesPreview): void {
    clear(out);

    const parts = [`${preview.lines.length} line${preview.lines.length === 1 ? '' : 's'} previewed by the server (engine ${preview.engine}` +
        `${preview.approximate ? ', an approximation of Vector' : ''})`];

    if (preview.store)
        parts.push(storeText(preview.store));

    if (preview.notPreviewed > 0)
        parts.push(`${preview.notPreviewed} not previewed: the preview ran out of time`);

    setText(summary, parts.join('. ') + '.');

    if (preview.ruleProblems.length > 0) {
        const list = el('ul', { className: 'small mb-2' });

        for (const problem of preview.ruleProblems)
            list.appendChild(el('li', { text: `${problem.kind} rule ${problem.id ?? '(no id)'} (${problem.scope}): ${problem.problem}` }));

        out.appendChild(el('div', { className: 'alert alert-warning py-2 mb-2', attrs: { role: 'alert', 'data-pl-preview-problems': '' } },
            el('div', { className: 'small fw-medium', text: 'Rules the preview cannot evaluate as Vector would:' }), list));
    }

    preview.lines.forEach((line, index) => out.appendChild(lineCard(line, index)));
}

function storeText(store: NonNullable<RulesPreview['store']>): string {
    const status = {
        ok: `Read from the store (the last ${store.windowHours} hours)`,
        off: 'No store is configured: there are no lines to read',
        noNames: 'No product of the type has lines to read',
        partial: `Read from the store in part (the last ${store.windowHours} hours); not read: ${store.failures.join('; ')}`,
        unavailable: `The store did not answer: ${store.failures.join('; ')}`,
    }[store.status] ?? store.status;

    return store.skipped > 0 ? `${status}; ${store.skipped} line(s) over 32 KB left out` : status;
}

function lineCard(line: PreviewLine, index: number): HTMLElement {
    const where = [line.product, line.host, `${line.application ?? '*'} / ${line.log ?? '*'}`].filter(part => part).join(' · ');
    const badges = el('span', { className: 'ms-auto d-flex gap-1' });

    if (line.dropped)
        badges.appendChild(el('span', { className: 'badge text-bg-secondary', text: 'not kept' }));
    else
        badges.appendChild(el('span', { className: 'badge text-bg-light border', text: `class: ${line.class ?? '(unmatched)'}` }));

    if (line.maskingFailed)
        badges.appendChild(el('span', { className: 'badge text-bg-danger', text: 'masking failed' }));

    if (line.ruleFailed)
        badges.appendChild(el('span', { className: 'badge text-bg-warning', text: `rule failed: ${line.ruleFailed}` }));

    if (line.redactions > 0)
        badges.appendChild(el('span', { className: 'badge text-bg-info', text: `${line.redactions} credential(s) redacted by the preview` }));

    const card = el('div', { className: 'border rounded p-2 mb-2', attrs: { 'data-pl-preview-line': String(index) } },
        el('div', { className: 'd-flex align-items-center small mb-1' }, el('span', { className: 'text-muted', text: `#${index + 1} ${where}` }), badges),
        el('pre', { className: 'small bg-body-tertiary border rounded p-1 mb-1 text-wrap', text: line.message ?? '', attrs: { 'data-pl-preview-message': '' } }));

    const fields = line.fields ?? {};

    if (Object.keys(fields).length > 0)
        card.appendChild(el('pre', { className: 'small mb-1', text: JSON.stringify(fields, null, 2), attrs: { 'data-pl-preview-fields': '' } }));

    const fired = line.rules.map(rule => `${rule.kind} ${rule.id ?? '(no id)'} (${rule.scope})${rule.kind === 'masking' ? ` ×${rule.count}` : ''}`);

    card.appendChild(el('div', { className: 'small text-muted', text: fired.length > 0 ? `Rules: ${fired.join(', ')}` : 'No rule fired.' }));

    for (const note of line.notes)
        card.appendChild(el('div', { className: 'small text-warning-emphasis', text: note }));

    return card;
}
