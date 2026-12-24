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
for (const phrase of [
    'refresource/City/', 'refresource/Jurisdiction/',
    'data/RegionMap/maps/legacy/city/', 'data/RegionMap/maps/legacy/jurisdiction/',
    '內政部國土測繪中心 2025 [鄉鎮市區界線(TWD97經緯度)](https://data.gov.tw/dataset/7441) `TOWN_MOI_1140318`',
    '內政部警政署 2026 [各縣(市)警察(分)局暨所屬分駐(派出)所地址資料](https://data.gov.tw/dataset/5958) `PoliceAddress1_1151204`',
    'National Land Surveying and Mapping Center, Ministry of the Interior, 2025 [Township boundary (TWD97 latitude and longitude)](https://data.gov.tw/en/datasets/7441) `TOWN_MOI_1140318`',
    'National Police Agency, Ministry of the Interior, 2026 [Police (branch) bureau and its resident (outpost) address information for each county (city).](https://data.gov.tw/en/datasets/5958) `PoliceAddress1_1151204`',
    '政府資料開放授權條款：<https://data.gov.tw/license>',
    'Open Government Data License: <https://data.gov.tw/license>'
]) {
    assert.ok(notices.includes(phrase), 'Missing map attribution for ' + phrase);
}
// Match the required wording in the attribution exhibit of each bundled license.
for (const file of ['licenses/OGDL-1.0-zh-TW.txt', 'licenses/OGDL-1.0-en.txt']) {
    const attribution = text(file).match(/^  (?:2|b)\. ((?:此開放資料依|The Open Data is made available).+)$/m);
    assert.ok(attribution && notices.includes(attribution[1]), 'Missing attribution from ' + file);
}
for (const doc of ['README.md', 'README.zh-TW.md', 'README.html', 'README.zh-TW.html']) {
    for (const file of ['LICENSE', 'THIRD_PARTY_NOTICES.md']) assert.ok(text(doc).includes(file), doc + ' must link to ' + file);
}
console.log('License audit passed for ' + files(vendor).length + ' vendor files, ' + (tracked.length - files(vendor).length) + ' license files, and bilingual notices.');
