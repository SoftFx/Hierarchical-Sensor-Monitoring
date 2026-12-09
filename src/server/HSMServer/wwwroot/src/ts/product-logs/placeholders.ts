// The placeholders of the two simple tabs (#2118): the parts of the first version that are drawn before they work, so the
// pages show the whole picture. Each is drawn one way: the class pl-not-yet (greyed, dashed), aria-disabled="true", a
// title saying what it will do, and a visible mark ("not working yet"). A placeholder button is disabled and has no click
// handler: nothing here calls the server or changes the page's draft.

import { Child, el } from './dom';

export const NotWorkingYet = 'not working yet';
export const NotInTheFirstVersion = 'not in the first version';

export function notYetMark(text: string = NotWorkingYet): HTMLElement {
    return el('span', { className: 'badge pl-not-yet-mark', text });
}

// A disabled button with its mark inside, so its accessible name says it does not work.
export function notYetButton(text: string, willDo: string, className = 'btn btn-sm btn-outline-secondary'): HTMLButtonElement {
    const node = el('button', { className: `${className} pl-not-yet`, attrs: { type: 'button', title: willDo, 'aria-disabled': 'true', 'data-pl-not-yet': '' } },
        text, ' ', notYetMark());
    node.disabled = true;

    return node;
}

// A value, row or node shown as an example or as a counter that is not counted yet.
export function notYet<K extends keyof HTMLElementTagNameMap>(tag: K, willDo: string, className: string, ...children: Child[]): HTMLElementTagNameMap[K] {
    return el(tag, { className: `${className} pl-not-yet`, attrs: { title: willDo, 'aria-disabled': 'true', 'data-pl-not-yet': '' } }, ...children);
}

// Where a module or a kind of a type's tree comes from: set here, on the type, or declared by the module's application
// through its collector (the latter not yet: only shown on the example).
export function originMark(origin: 'set here' | 'application'): HTMLElement {
    return el('span', { className: `badge pl-origin pl-origin-${origin === 'application' ? 'application' : 'here'} ms-2`, text: origin });
}
