import { mkdirSync, writeFileSync } from 'node:fs';
import path from 'node:path';

// Opt-in evidence retained by the caller, outside disposable test output.
export async function captureBrowserEvidence(page, name, details = {}) {
    const directory = process.env.B4A_TEST_EVIDENCE_DIR;
    if (!directory || !page || page.isClosed()) return;
    if (!/^[a-z0-9_-]+$/i.test(name)) throw new Error('Invalid evidence name');
    mkdirSync(directory, { recursive: true });
    const stem = path.join(directory, `${name}-${Date.now()}`);
    await page.screenshot({ path: `${stem}.png`, fullPage: details.fullPage ?? true });
    writeFileSync(`${stem}.json`, JSON.stringify({
        capturedAt: new Date().toISOString(), url: page.url(),
        viewport: page.viewportSize(), ...details,
    }, null, 2));
    console.log(`Browser evidence: ${stem}.png`);
}
