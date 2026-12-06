// The Deletion tab of the product logs page (#2043, step 8.7, D4): deletion of stored lines by filter in two steps. The
// preview counts what the server's filter (names AND application AND log AND window AND (extra)) matches per class and
// tenant and answers a token that confirms exactly that deletion for this user for 10 minutes, once; the confirmation
// sends the same request, the window the preview answered and the token. Any change to the form drops the confirmation.
// Filters, names, applications and logs are text (any holder of a write login writes any of them): textContent only.

import * as api from './api';
import { LogDeletionPreview, LogDeletionRequest, LogDeletionRun, LogDeletions } from './api';
import { button, byId, cell, clear, el, noteRow, setEnabled, setText, show, time, whileSaving } from './dom';
import { clearErrors, reportFailure, showBanner } from './errors';
import { ProductsTab } from './products';

export interface DeletionTab {
    load(): Promise<void>;
}

const TaskColumns = 6;
const RunningColumns = 6;
const RecentColumns = 8;

export function initDeletion(products: ProductsTab): DeletionTab {
    const banner = byId('plDeletionBanner');
    const form = byId('plDeletionForm');
    const productPicker = byId<HTMLSelectElement>('plDeletionProduct');
    const nameGroup = byId('plDeletionNameGroup');
    const tenantGroup = byId('plDeletionTenantGroup');
    const nameInput = byId<HTMLInputElement>('plDeletionName');
    const tenantInput = byId<HTMLInputElement>('plDeletionTenant');
    const classPicker = byId<HTMLSelectElement>('plDeletionClass');
    const applicationInput = byId<HTMLInputElement>('plDeletionApplication');
    const logInput = byId<HTMLInputElement>('plDeletionLog');
    const fromInput = byId<HTMLInputElement>('plDeletionFrom');
    const toInput = byId<HTMLInputElement>('plDeletionTo');
    const extraInput = byId<HTMLInputElement>('plDeletionExtra');
    const previewButton = byId<HTMLButtonElement>('plDeletionPreview');
    const note = byId('plDeletionNote');
    const errors = byId('plDeletionErrors');
    const result = byId('plDeletionResult');
    const summary = byId('plDeletionSummary');
    const tasks = byId('plDeletionTasks');
    const confirm = byId('plDeletionConfirm');
    const runButton = byId<HTMLButtonElement>('plDeletionRun');
    const expiry = byId('plDeletionExpiry');
    const outcome = byId('plDeletionOutcome');
    const classesNote = byId('plDeletionClasses');
    const running = byId('plDeletionRunning');
    const recent = byId('plDeletionRecent');

    // The request the shown preview answered, with its window and token; null once the form changed or it was run.
    let confirmed: (LogDeletionRequest & { confirmationToken: string }) | null = null;
    let loading = 0;


    function fillProducts(): void {
        const selected = productPicker.value;

        clear(productPicker);
        productPicker.appendChild(el('option', { text: 'None: a store name', attrs: { value: '' } }));

        for (const product of products.products())
            productPicker.appendChild(el('option', { text: product.productName, attrs: { value: product.productId } }));

        productPicker.value = selected;

        if (productPicker.value !== selected)
            productPicker.value = '';

        showNameFields();
    }

    // A product's names are each in their own tenant; a store name is one name, in one tenant or every one.
    function showNameFields(): void {
        const byName = productPicker.value === '';

        show(nameGroup, byName);
        show(tenantGroup, byName);
    }

    function fillClasses(deletions: LogDeletions): void {
        const selected = classPicker.value;

        clear(classPicker);
        classPicker.appendChild(el('option', { text: 'All classes', attrs: { value: '' } }));

        for (const storeClass of deletions.classes)
            classPicker.appendChild(el('option', {
                text: storeClass.deletionAvailable ? storeClass.storageClass : `${storeClass.storageClass} (no deletion)`,
                attrs: { value: storeClass.storageClass },
            }));

        classPicker.value = selected;

        if (classPicker.value !== selected)
            classPicker.value = '';
    }

    function optional(input: HTMLInputElement): string | null {
        const value = input.value.trim();

        return value === '' ? null : value;
    }

    // A datetime-local value is read as UTC; without seconds they are added.
    function utc(input: HTMLInputElement): string | null {
        const value = input.value.trim();

        if (value === '')
            return null;

        return (value.length === 16 ? `${value}:00` : value) + 'Z';
    }

    function request(): LogDeletionRequest {
        const productId = productPicker.value || null;

        return {
            productId,
            name: productId ? null : optional(nameInput),
            tenant: productId ? null : optional(tenantInput),
            storageClass: classPicker.value || null,
            application: optional(applicationInput),
            log: optional(logInput),
            from: utc(fromInput),
            to: utc(toInput),
            extra: optional(extraInput),
        };
    }

    // Anything changed after the preview: its token no longer confirms what the form says.
    function dropConfirmation(): void {
        if (!confirmed)
            return;

        confirmed = null;
        show(confirm, false);
        setText(expiry, '');
        setText(note, 'The form changed: preview again to delete.');
    }

    async function preview(): Promise<void> {
        const sent = request();

        confirmed = null;
        show(confirm, false);
        show(outcome, false);
        clearErrors(form, errors);
        setText(note, 'Counting in the store…');

        const answer = await whileSaving(form, () => api.post<LogDeletionPreview>('PreviewDeletion', undefined, sent));

        setText(note, '');

        if (api.failed(answer)) {
            show(result, false);
            reportFailure(form, answer, errors);
            return;
        }

        renderPreview(answer.data);

        if (answer.data.confirmationToken) {
            confirmed = { ...sent, from: answer.data.from, to: answer.data.to, confirmationToken: answer.data.confirmationToken };
            setText(runButton, `Delete ${answer.data.lines} line(s)`);
            setText(expiry, `Cannot be undone. The confirmation expires at ${time(answer.data.expiresAt)}.`);
            show(confirm, true);
        }
    }

    function renderPreview(data: LogDeletionPreview): void {
        clear(tasks);

        const failed = data.tasks.filter(t => t.status !== 'ok');

        setText(summary, failed.length > 0
            ? `Not every class and tenant could be counted (${failed.map(t => `${t.storageClass} ${t.tenant}: ${t.status}`).join('; ')}): nothing can be deleted until all are.`
            : data.lines === 0
                ? `Nothing matches between ${time(data.from)} and ${time(data.to)}: there is nothing to delete.`
                : `${data.lines} line(s) between ${time(data.from)} and ${time(data.to)} would be deleted.`);

        for (const task of data.tasks)
            tasks.appendChild(el('tr', {},
                cell(task.storageClass),
                cell(task.tenant),
                cell(task.status),
                cell(String(task.lines), 'text-end'),
                groupsCell(task),
                cell(task.filter, 'font-monospace small text-break')));

        if (tasks.childElementCount === 0)
            tasks.appendChild(noteRow('No class or tenant to delete from.', TaskColumns));

        show(result, true);
    }

    function groupsCell(task: LogDeletionPreview['tasks'][number]): HTMLTableCellElement {
        const node = el('td', { className: 'small' });

        if (task.groups.length === 0)
            return node;

        node.appendChild(el('ul', { className: 'mb-0 ps-3' },
            ...task.groups.map(g => el('li', { text: `${g.name ?? '(no name)'} / ${g.application ?? '(no application)'} / ${g.log ?? '(no log)'}: ${g.lines}` }))));

        if (task.truncated)
            node.appendChild(el('div', { className: 'text-muted', text: 'Only the largest groups are shown.' }));

        return node;
    }

    async function run(): Promise<void> {
        if (!confirmed)
            return;

        const sent = confirmed;

        confirmed = null;
        show(confirm, false);

        const answer = await whileSaving([form, result], () => api.post<LogDeletionRun>('RunDeletion', undefined, sent));

        if (api.failed(answer)) {
            reportFailure(form, answer, errors);
            setText(note, 'Nothing was deleted by this confirmation: preview again.');
            await load();
            return;
        }

        const started = answer.data.tasks.filter(t => t.status === 'ok');
        const refused = answer.data.tasks.filter(t => t.status !== 'ok');

        setText(outcome, `Deletion started: ${started.map(t => `${t.storageClass} ${t.tenant} task ${t.taskId}`).join(', ')}.`
            + (refused.length > 0 ? ` Not started: ${refused.map(t => `${t.storageClass} ${t.tenant} (${t.status})`).join(', ')}.` : '')
            + ' The store deletes in the background.');
        show(outcome, true);
        await load();
    }

    async function stop(storageClass: string, taskId: string): Promise<void> {
        const answer = await whileSaving(running, () => api.post<unknown>('StopDeletion', { storageClass, taskId }));

        showBanner(banner, api.failed(answer) ? `Task ${taskId} was not stopped: ${answer.message}` : null);
        await load();
    }

    async function load(): Promise<void> {
        const token = ++loading;

        fillProducts();

        const answer = await api.get<LogDeletions>('Deletions');

        if (token !== loading)
            return;

        if (api.failed(answer)) {
            showBanner(banner, answer.message);
            return;
        }

        const deletions = answer.data;
        const unavailable = deletions.classes.filter(c => !c.deletionAvailable).map(c => c.storageClass);
        const failures = deletions.classes.flatMap(c => c.failures.map(f => `${c.storageClass} ${f}`));

        showBanner(banner, deletions.mode === 'off'
            ? 'The log store is not configured: there is nothing to delete.'
            : failures.length > 0 ? `The running deletions of some tenants could not be listed: ${failures.join('; ')}.` : null);

        setEnabled(previewButton, deletions.mode !== 'off');
        setText(classesNote, unavailable.length > 0
            ? `No deletion in: ${unavailable.join(', ')} (an existing store needs a delete login for the class).`
            : '');

        fillClasses(deletions);
        renderRunning(deletions);
        renderRecent(deletions);
    }

    function renderRunning(deletions: LogDeletions): void {
        clear(running);

        for (const storeClass of deletions.classes)
            for (const task of storeClass.running)
                running.appendChild(el('tr', {},
                    cell(storeClass.storageClass),
                    cell(task.taskId),
                    cell(task.tenants.join(', ')),
                    cell(time(task.startedAt)),
                    cell(task.filter, 'font-monospace small text-break'),
                    el('td', {}, button('Stop', 'btn btn-sm btn-outline-danger', () => void stop(storeClass.storageClass, task.taskId),
                        'Stops the deletion; lines already deleted stay deleted.'))));

        if (running.childElementCount === 0)
            running.appendChild(noteRow('No deletion is running.', RunningColumns));
    }

    function renderRecent(deletions: LogDeletions): void {
        clear(recent);

        for (const record of deletions.recent)
            recent.appendChild(el('tr', {},
                cell(time(record.at)),
                cell(record.by),
                cell(record.storageClass),
                cell(record.tenant),
                cell(record.taskId),
                cell(String(record.lines), 'text-end'),
                cell(record.filter, 'font-monospace small text-break'),
                cell(record.running ? 'yes' : 'no')));

        if (recent.childElementCount === 0)
            recent.appendChild(noteRow('No deletion was started since the server started.', RecentColumns));
    }


    productPicker.addEventListener('change', showNameFields);
    form.addEventListener('input', dropConfirmation);
    form.addEventListener('change', dropConfirmation);
    previewButton.addEventListener('click', () => void preview());
    runButton.addEventListener('click', () => void run());
    byId('plDeletionRefresh').addEventListener('click', () => void load());
    products.onListChanged(fillProducts);
    fillProducts();

    return { load };
}
