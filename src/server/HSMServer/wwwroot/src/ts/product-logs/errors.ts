// Failures of the page's actions (#2043): the field keys of a 400 or 422 (`details`) are matched to the elements of a
// scope that carry the same data-error-key, which turn is-invalid; a key no field carries goes to the scope's summary.
// Messages are text: they can quote a name the administrator typed or the store holds.

import { ApiFail } from './api';
import { clear, el, setText, show } from './dom';

export function clearErrors(scope: HTMLElement, summary?: HTMLElement | null): void {
    scope.querySelectorAll('.is-invalid').forEach(node => node.classList.remove('is-invalid'));
    scope.querySelectorAll<HTMLElement>('[data-error-for]').forEach(node => setText(node, ''));
    scope.querySelectorAll('[data-error-generated]').forEach(node => node.remove());

    if (summary) {
        clear(summary);
        show(summary, false);
    }
}

// The keys are compared as strings, never put into a selector: a key can carry any character.
export function showErrors(scope: HTMLElement, details: Record<string, string[]>, summary: HTMLElement | null, message?: string): string[] {
    clearErrors(scope, summary);

    const unmatched: string[] = [];
    const fields = Array.from(scope.querySelectorAll<HTMLElement>('[data-error-key]'));
    const feedbacks = Array.from(scope.querySelectorAll<HTMLElement>('[data-error-for]'));

    for (const [key, messages] of Object.entries(details)) {
        const text = messages.join(' ');
        const matched = fields.filter(field => field.dataset.errorKey === key);

        if (matched.length === 0) {
            unmatched.push(key ? `${key}: ${text}` : text);
            continue;
        }

        matched.forEach(field => field.classList.add('is-invalid'));

        const feedback = feedbacks.find(node => node.dataset.errorFor === key);

        if (feedback)
            setText(feedback, text);
        else
            matched[0].insertAdjacentElement('afterend', el('div', { className: 'invalid-feedback d-block', text, attrs: { 'data-error-generated': '' } }));
    }

    if (summary && (unmatched.length > 0 || Object.keys(details).length === 0 && message))
        showSummary(summary, Object.keys(details).length === 0 ? message ?? '' : 'The change was refused:', unmatched);

    return unmatched;
}

// Any failure of an action in a scope: field errors where they belong, everything else in the summary.
export function reportFailure(scope: HTMLElement, failure: ApiFail, summary: HTMLElement | null): void {
    if (Object.keys(failure.details).length > 0 && (failure.status === 400 || failure.status === 422))
        showErrors(scope, failure.details, summary, failure.message);
    else {
        clearErrors(scope, summary);

        if (summary)
            showSummary(summary, failure.message, []);
    }
}

export function showSummary(summary: HTMLElement, title: string, lines: string[]): void {
    clear(summary);
    summary.appendChild(el('div', { text: title }));

    if (lines.length > 0)
        summary.appendChild(el('ul', { className: 'mb-0' }, ...lines.map(line => el('li', { text: line }))));

    show(summary, true);
}

export function showBanner(banner: HTMLElement, text: string | null): void {
    setText(banner, text ?? '');
    show(banner, !!text);
}

// The stored rows an answer comes from that cannot be read: what is shown in their place is not what is stored.
export function unreadableText(rows: string[] | undefined | null): string | null {
    return rows && rows.length > 0
        ? `Stored rows cannot be read: ${rows.join(', ')}. What is shown in their place is not what is stored, and a change to them is refused until they are repaired.`
        : null;
}
