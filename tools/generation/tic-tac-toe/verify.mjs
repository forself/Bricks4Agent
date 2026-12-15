import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { existsSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import path from 'node:path';

const contentTypes = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.json': 'application/json' };

export async function verifyGame(siteDir, title) {
    const { chromium } = await import('playwright');
    const edge = path.join(process.env['ProgramFiles(x86)'] || '', 'Microsoft', 'Edge', 'Application', 'msedge.exe');
    const executablePath = process.env.B4A_GAME_BROWSER_PATH || (existsSync(edge) ? edge : undefined);
    const browser = await chromium.launch({ executablePath });
    const root = path.resolve(siteDir);
    const server = createServer(async (req, res) => {
        try {
            const pathname = decodeURIComponent(new URL(req.url, 'http://localhost').pathname);
            if (pathname === '/favicon.ico') return res.writeHead(204).end();
            const file = path.resolve(root, '.' + (pathname === '/' ? '/index.html' : pathname));
            if (!file.startsWith(root + path.sep)) return res.writeHead(404).end();
            const bytes = await readFile(file);
            res.writeHead(200, { 'Content-Type': contentTypes[path.extname(file)] || 'application/octet-stream' }).end(bytes);
        } catch {
            res.writeHead(404).end();
        }
    });
    try {
        await new Promise((resolve, reject) => {
            server.once('error', reject);
            server.listen(0, '127.0.0.1', resolve);
        });
        const origin = `http://127.0.0.1:${server.address().port}`;
        for (const viewport of [{ width: 1280, height: 800 }, { width: 360, height: 740 }]) {
            const context = await browser.newContext({ viewport, serviceWorkers: 'block' });
            try {
                const errors = [];
                await context.route('**/*', route => {
                    if (new URL(route.request().url()).origin === origin) return route.continue();
                    errors.push('external resource');
                    return route.abort();
                });
                const page = await context.newPage();
                page.setDefaultTimeout(6000);
                page.on('pageerror', error => errors.push(error.message));
                page.on('response', response => {
                    if (response.status() >= 400) errors.push(`HTTP ${response.status()} ${new URL(response.url()).pathname}`);
                });
                await page.goto(origin, { waitUntil: 'load' });
                const cells = page.locator('#board button.basic-btn');
                const reset = page.locator('#reset button.basic-btn');
                try {
                    await cells.last().waitFor();
                } catch (error) {
                    throw new Error(`Game did not initialize: ${errors.join('; ')}`, { cause: error });
                }
                assert.equal(await cells.count(), 9);
                assert.equal(await page.locator('#project').textContent(), title);
                assert(await page.evaluate(() => document.documentElement.scrollWidth === innerWidth));
                const play = async moves => {
                    for (const index of moves) await cells.nth(index).click();
                };
                await cells.first().press('Enter');
                assert(await cells.first().isDisabled());
                await play([3, 1, 4, 2]);
                assert.equal(await page.locator('#score-x').textContent(), '1');
                assert.equal(await page.locator('#board .winning').count(), 3);
                assert.equal(await page.locator('#board button:disabled').count(), 9);
                await reset.click();
                assert.equal(await page.locator('#board button:enabled').count(), 9);
                await play([0, 3, 1, 4, 8, 5]);
                assert.equal(await page.locator('#score-o').textContent(), '1');
                await reset.click();
                await play([0, 1, 2, 4, 3, 5, 7, 6, 8]);
                assert.equal(await page.locator('#score-draw').textContent(), '1');
                await reset.click();
                assert.equal(await page.locator('#board button:enabled').count(), 9);
                assert.equal(await page.locator('#score-x').textContent(), '1');
                assert.deepEqual(errors, []);
            } finally {
                await context.close();
            }
        }
        process.stderr.write('Tic-tac-toe browser QA passed (desktop and mobile; X, O, draw, reset).\n');
    } finally {
        try {
            await browser.close();
        } finally {
            if (server.listening) await new Promise(resolve => server.close(resolve));
        }
    }
}
