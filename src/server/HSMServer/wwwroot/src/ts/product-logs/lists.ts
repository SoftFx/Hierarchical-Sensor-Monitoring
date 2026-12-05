// Shared pieces of the whole-list editors of the Product types tab (#2043): a draft list edited in place, each item a card
// whose controls carry the 422 keys of its members.

import { button, el } from './dom';

export interface ListOptions {
    // The ids of the controls: <idPrefix><index>_<member>.
    idPrefix: string;
    // The 422 keys: <keyPrefix>[i].<member>.
    keyPrefix: string;
    // The draft changed (mark it dirty).
    onChange: () => void;
    // The list must be drawn again (an item was added, removed, moved or changed its kind).
    rerender: () => void;
}

// Up, down and remove for the item at index: order matters in rule lists (the first rule that matches a line applies).
export function itemButtons<T>(list: T[], index: number, options: Pick<ListOptions, 'onChange' | 'rerender'>, what: string): HTMLElement {
    const change = (action: () => void) => () => {
        action();
        options.onChange();
        options.rerender();
    };

    const up = button('Up', 'btn btn-sm btn-outline-secondary', change(() => list.splice(index - 1, 0, ...list.splice(index, 1))), `Move the ${what} up`);
    const down = button('Down', 'btn btn-sm btn-outline-secondary', change(() => list.splice(index + 1, 0, ...list.splice(index, 1))), `Move the ${what} down`);

    up.disabled = index === 0;
    down.disabled = index === list.length - 1;

    return el('div', { className: 'btn-group btn-group-sm ms-auto' },
        up,
        down,
        button('Remove', 'btn btn-sm btn-outline-danger', change(() => list.splice(index, 1)), `Remove the ${what}`));
}

// The members of an item the page sends: an empty one is left out, so the server reads it as absent.
export function withoutEmpty<T extends object>(item: T): T {
    const copy = { ...item } as Record<string, unknown>;

    for (const [member, value] of Object.entries(copy))
        if (value === null || value === undefined || value === '')
            delete copy[member];

    return copy as T;
}
