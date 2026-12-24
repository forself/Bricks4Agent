// Offline integrity gate for the source distribution. No package installation required.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync, readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';

const root = fileURLToPath(new URL('../../', import.meta.url));
const read = name => readFileSync(join(root, name));
const text = name => read(name).toString('utf8');
const manifest = JSON.parse(text('licenses/inventory.json'));
const notices = text('THIRD_PARTY_NOTICES.md');
const vendor = 'packages/javascript/browser/ui_components/vendor';
function files(dir) {
    return readdirSync(join(root, dir), { withFileTypes: true }).flatMap(entry => {
        const name = dir + '/' + entry.name;
        return entry.isDirectory() ? files(name) : [name];
    });
}
const tracked = ['LICENSE', ...files('licenses').filter(name => name !== 'licenses/inventory.json'), ...files(vendor)];
assert.deepEqual(Object.keys(manifest).sort(), tracked.sort(), 'Review any new or removed vendor files or licenses');
for (const name of tracked) {
    const hash = createHash('sha256').update(read(name)).digest('hex');
    assert.equal(hash, manifest[name], 'Review license or vendor change in ' + name);
    if (!name.startsWith(vendor + '/')) assert.ok(notices.includes('](' + name + ')'), 'Missing license link for ' + name);
}
assert.match(text('LICENSE'), /^MIT License\n\nCopyright \(c\) 2026 Bricks4Agent contributors/);
assert.equal(JSON.parse(text('package.json')).license, 'MIT');
for (const phrase of ['第三方授權通知', 'Third-party notices', 'Leaflet 1.9.4', 'html2canvas 1.4.1', 'Material Design Icons', '2022 Niklas von Hertzen', 'Microsoft Corporation']) {
    assert.ok(notices.includes(phrase), 'Missing notice for ' + phrase);
}
for (const doc of ['README.md', 'README.zh-TW.md', 'README.html', 'README.zh-TW.html']) {
    for (const file of ['LICENSE', 'THIRD_PARTY_NOTICES.md']) assert.ok(text(doc).includes(file), doc + ' must link to ' + file);
}
console.log('License audit passed for ' + files(vendor).length + ' vendor files, ' + (tracked.length - files(vendor).length) + ' license files, and bilingual notices.');
