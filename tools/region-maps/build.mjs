// Regenerate all maps from the two official datasets. A dry run writes only
// to the supplied output directory. --publish replaces the repository assets.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { crc32 } from 'node:zlib';
import { LEGACY_REGION_MAP_LAYOUTS as layouts } from '../../packages/javascript/browser/ui_components/data/RegionMap/LegacyRegionMapLayouts.js';
import { readGovernmentData } from './sources.mjs';
import { draw } from './render.mjs';

function attribute(png, police) {
    const lines = [
        '內政部國土測繪中心 2025 鄉鎮市區界線(TWD97經緯度) TOWN_MOI_1140318',
        'National Land Surveying and Mapping Center, Ministry of the Interior, 2025. Township boundary (TWD97 latitude and longitude). TOWN_MOI_1140318',
        'https://data.gov.tw/dataset/7441'
    ];
    if (police) lines.push(
        '內政部警政署 2026 各縣(市)警察(分)局暨所屬分駐(派出)所地址資料 PoliceAddress1_1151204',
        'National Police Agency, Ministry of the Interior, 2026. Police (branch) bureau and its resident (outpost) address information for each county (city). PoliceAddress1_1151204',
        'https://data.gov.tw/dataset/5958',
        '警察機關位置與行政區界示意，並非警察轄界。Office locations and administrative boundaries, not precinct jurisdictions.'
    );
    lines.push(
        '此開放資料依政府資料開放授權條款 (Open Government Data License) 進行公眾釋出，使用者於遵守本條款各項規定之前提下，得利用之。',
        'The Open Data is made available to the public under the Open Government Data License, User can make use of it when complying to the condition and obligation of its terms.',
        '政府資料開放授權條款第1版 / Open Government Data License v1.0 https://data.gov.tw/license',
        'Bricks4Agent 重新投影、簡化、分幅與標註。非官方地圖。Reprojected, simplified, arranged and labeled by Bricks4Agent. Unofficial reference map.'
    );
    const itxt = Buffer.concat([Buffer.from('iTXtAttribution'), Buffer.alloc(5), Buffer.from(lines.join('\n'))]);
    const size = Buffer.alloc(4), crc = Buffer.alloc(4);
    size.writeUInt32BE(itxt.length - 4);
    crc.writeUInt32BE(crc32(itxt));
    // Place the new chunk immediately after the 13-byte IHDR.
    return Buffer.concat([png.subarray(0, 33), size, itxt, crc, png.subarray(33)]);
}

const sizes = {
    'city/Taipei.png': [1516, 1137],
    'city/Taoyuan.png': [1516, 1137],
    'jurisdiction/Taoyuan.png': [1418, 1070]
};
const [source, output] = process.argv.slice(2);
assert(source && output, 'Usage: node build.mjs <extracted-government-files> <preview-directory | --publish>');
const publish = output === '--publish';
const ui = fileURLToPath(new URL('../../packages/javascript/browser/ui_components/', import.meta.url));
const data = readGovernmentData(source);
const results = new Map();
for (const [catalog, views] of Object.entries(layouts)) {
    for (const layout of Object.values(views)) {
        const key = catalog + '/' + layout.image;
        const [width, height] = sizes[key] ?? [1600, 1200];
        const bytes = draw(layout, catalog, data, width, height);
        results.set(key, attribute(bytes, catalog === 'jurisdiction' && layout.image !== 'Taiwan.png'));
    }
}
results.set('jurisdiction/全臺灣.png', results.get('jurisdiction/Taiwan.png'));
assert.equal(results.size, 52);
const hashes = {};
for (const key of [...results.keys()].sort()) {
    const png = results.get(key);
    const [catalog, name] = key.split('/');
    const targets = publish ? [
        join(ui, 'data/RegionMap/maps/legacy', catalog),
        join(ui, 'refresource', catalog === 'city' ? 'City' : 'Jurisdiction')
    ] : [join(output, catalog)];
    for (const dir of targets) {
        mkdirSync(dir, { recursive: true });
        writeFileSync(join(dir, name), png);
    }
    hashes[key] = createHash('sha256').update(png).digest('hex');
}
writeFileSync(publish ? new URL('./checksums.json', import.meta.url) : join(output, 'checksums.json'),
    JSON.stringify(hashes, null, 2) + '\n');
console.log('Rendered 52 maps, 368 townships and districts, 163 police facilities, 575 counter slots.');
