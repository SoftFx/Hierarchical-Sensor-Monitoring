// The product logs page (#2043; since #2118 mockup v4, owner 2026-12-17: the Products grid and the Templates tab): reads
// the page's JSON block and starts the page. ?tab=types&type=<name> opens a template. Runs only on that page. The scripts
// of the former tabs (module-logs.ts, products.ts, types.ts, names.ts, hosts.ts and what only they use) are not loaded.

import { PageData } from './api';
import { byId } from './dom';
import { initTemplatesPage } from './templates-page';

function start(): void {
    if (!document.getElementById('productLogsPage'))
        return;

    // A JSON block, never markup: its text is parsed as data.
    initTemplatesPage(JSON.parse(byId('productLogsData').textContent || '{}') as PageData);
}

if (document.readyState === 'loading')
    document.addEventListener('DOMContentLoaded', start);
else
    start();
