import assert from 'node:assert/strict';
import { test } from 'node:test';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { checkLibDocLinks } from './check-lib-doc-links.mjs';

function fixture(files) {
    const browser = mkdtempSync(path.join(os.tmpdir(), 'b4a-doclinks-'));
    for (const name of ['ui_components', 'page-generator', 'custom_components']) mkdirSync(path.join(browser, name), { recursive: true });
    for (const [relative, content] of Object.entries(files)) {
        const target = path.join(browser, relative);
        mkdirSync(path.dirname(target), { recursive: true });
        writeFileSync(target, content);
    }
    return browser;
}

function check(files) {
    const browser = fixture(files);
    try { return checkLibDocLinks(browser).violations; }
    finally { rmSync(browser, { recursive: true, force: true }); }
}

test('links that stay inside the published lib directories pass', () => {
    assert.deepEqual(check({
        'ui_components/README.md': '[guide](./GUIDE.md) [gen](../page-generator/README.md#top) [web](https://example.com/x)',
        'ui_components/GUIDE.md': '# guide',
        'page-generator/README.md': '# gen',
        'ui_components/README.html': '<a href="GUIDE.html">guide</a><a href="#top">top</a><a href="mailto:a@b">m</a>',
        'ui_components/GUIDE.html': '<p>guide</p>',
    }), []);
});

test('the 4717e63 regression is caught in both the Markdown source and its HTML twin', () => {
    const violations = check({
        'ui_components/DESIGN-SYSTEM.md': '完整調用約定見 [/AGENT-UI-GUIDE.md](../../../../AGENT-UI-GUIDE.md)。',
        'custom_components/README.html': '<a href="../../../../CUSTOM-COMPONENTS.html"><code>CUSTOM-COMPONENTS.md</code></a>',
    });
    assert.equal(violations.length, 2, violations.join('\n'));
    assert.match(violations.join('\n'), /\[逃出 lib\] ui_components\/DESIGN-SYSTEM\.md/);
    assert.match(violations.join('\n'), /\[逃出 lib\] custom_components\/README\.html/);
});

test('fixing only the HTML twin still fails on the Markdown source (the 8911b90 gap)', () => {
    const violations = check({
        'custom_components/README.md': '範例見 [`CUSTOM-COMPONENTS.md`](../../../../CUSTOM-COMPONENTS.md)。',
        'custom_components/README.html': '<p>範例位於 repository 根目錄的 <code>CUSTOM-COMPONENTS.md</code>。</p>',
    });
    assert.deepEqual(violations, ['[逃出 lib] custom_components/README.md → ../../../../CUSTOM-COMPONENTS.md']);
});

test('root-absolute and missing targets are rejected; code samples are not links', () => {
    const violations = check({
        'ui_components/THEME.md': [
            '```html',
            '<link rel="stylesheet" href="/lib/ui_components/theme.css">',
            '```',
            'inline `<a href="../../../../X.html">` sample',
            '[abs](/theme.css) [gone](./missing.md) [ref]: ../../outside.md',
        ].join('\n'),
        'ui_components/THEME.html': '<pre><code>&lt;link href=&quot;/lib/x.css&quot;&gt;</code></pre>',
    });
    assert.deepEqual(new Set(violations), new Set([
        '[根絕對路徑] ui_components/THEME.md → /theme.css',
        '[目標不存在] ui_components/THEME.md → ./missing.md',
    ]));
    assert.equal(violations.length, 2);
});

test('reference-style Markdown links are checked', () => {
    const violations = check({ 'page-generator/README.md': 'see [guide][g]\n\n[g]: ../../../../AGENT-UI-GUIDE.md\n' });
    assert.deepEqual(violations, ['[逃出 lib] page-generator/README.md → ../../../../AGENT-UI-GUIDE.md']);
});
