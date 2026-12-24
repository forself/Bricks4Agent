// Check both published PNG trees offline, without the map generator or its inputs.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readdirSync, readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';
import { crc32, inflateSync } from 'node:zlib';
import { LEGACY_REGION_MAP_LAYOUTS as layouts } from '../../packages/javascript/browser/ui_components/data/RegionMap/LegacyRegionMapLayouts.js';

const ui = fileURLToPath(new URL('../../packages/javascript/browser/ui_components/', import.meta.url));
const signature = Buffer.from('89504e470d0a1a0a', 'hex');
// Pin ordered marker codes, anchors and image bindings independently of the renderer.
assert.equal(createHash('sha256').update(JSON.stringify(layouts)).digest('hex'),
    'c9d4cbdb85a75d615e51d937d802e2a252d342d04477868300b45238a4d7fffe',
    'Review changed view or marker coordinates against the map labels');
const utf8 = new TextDecoder('utf-8', { fatal: true });
const specialSizes = {
    'city/Taipei.png': [1516, 1137],
    'city/Taoyuan.png': [1516, 1137],
    'jurisdiction/Taoyuan.png': [1418, 1070]
};
const mapCredits = [
    '內政部國土測繪中心', 'National Land Surveying and Mapping Center',
    'TOWN_MOI_1140318', 'https://data.gov.tw/dataset/7441',
    '政府資料開放授權條款', 'Open Government Data License', 'https://data.gov.tw/license'
];
const policeCredits = [
    '警政署', 'National Police Agency', 'PoliceAddress1_1151204', 'https://data.gov.tw/dataset/5958'
];

// iTXt has two null-terminated fields between the compression bytes and the UTF-8 text.
function readText(type, data, key) {
    let pos = 0;
    function field() {
        const end = data.indexOf(0, pos);
        assert.ok(end >= pos, key + ': invalid ' + type + ' field');
        const value = data.toString('latin1', pos, end);
        pos = end + 1;
        return value;
    }
    const keyword = field();
    const compressed = type === 'iTXt' ? data[pos++] : Number(type === 'zTXt');
    assert.ok(compressed === 0 || compressed === 1, key + ': invalid compression flag');
    if (type !== 'tEXt') assert.equal(data[pos++], 0, key + ': invalid compression method');
    if (type === 'iTXt') {
        field(); // language tag
        field(); // translated keyword
    }
    const raw = data.subarray(pos);
    const bytes = compressed ? inflateSync(raw, { maxOutputLength: 131072 }) : raw;
    const value = type === 'iTXt' ? utf8.decode(bytes) : bytes.toString('latin1');
    assert.doesNotMatch(keyword + ' ' + value, /celsys|clip studio paint/i, key + ': legacy software metadata');
    if (keyword !== 'Attribution') return null;
    assert.equal(type, 'iTXt', key + ': Attribution must be iTXt');
    assert.equal(compressed, 0, key + ': Attribution must be uncompressed');
    assert.ok(!value.includes('\0'), key + ': embedded null in Attribution');
    return value;
}

function verifyPng(png, key, police) {
    assert.ok(png.subarray(0, 8).equals(signature), key + ': not a PNG');
    let attribution = null;
    let image = false;
    let ended = false;
    for (let pos = 8; pos < png.length;) {
        assert.ok(pos + 12 <= png.length && !ended, key + ': invalid PNG chunk');
        const size = png.readUInt32BE(pos);
        const type = png.toString('latin1', pos + 4, pos + 8);
        const end = pos + size + 12;
        assert.ok(end <= png.length, key + ': truncated ' + type);
        const data = png.subarray(pos + 8, end - 4);
        assert.equal(crc32(png.subarray(pos + 4, end - 4)), png.readUInt32BE(end - 4), key + ': invalid PNG CRC');
        if (pos === 8) {
            assert.equal(type, 'IHDR', key + ': missing PNG header');
            assert.equal(size, 13, key + ': invalid PNG header');
            assert.deepEqual([data.readUInt32BE(0), data.readUInt32BE(4)], specialSizes[key] ?? [1600, 1200], key + ': wrong dimensions');
        }
        if (['iTXt', 'tEXt', 'zTXt'].includes(type)) {
            const value = readText(type, data, key);
            if (value !== null) {
                assert.equal(attribution, null, key + ': duplicate Attribution');
                attribution = value;
            }
        }
        if (type === 'IDAT' && size) image = true;
        if (type === 'IEND') {
            assert.equal(size, 0, key + ': invalid PNG end');
            ended = true;
        }
        pos = end;
    }
    assert.ok(image && ended, key + ': incomplete PNG');
    assert.ok(attribution, key + ': missing bilingual Attribution iTXt');
    for (const phrase of police ? [...mapCredits, ...policeCredits] : mapCredits) {
        assert.ok(attribution.includes(phrase), key + ': missing attribution for ' + phrase);
    }
}

const digests = {};
assert.deepEqual(Object.keys(layouts).sort(), ['city', 'jurisdiction']);
for (const [catalog, folder, views, markers] of [['city', 'City', 28, 390], ['jurisdiction', 'Jurisdiction', 23, 185]]) {
    const entries = Object.values(layouts[catalog]);
    assert.equal(entries.length, views, catalog + ': view count');
    assert.equal(entries.reduce((n, entry) => n + entry.markers.length, 0), markers, catalog + ': marker count');
    const names = entries.map(entry => entry.image);
    if (catalog === 'jurisdiction') names.push('全臺灣.png'); // Gallery alias, no additional marker layout.
    names.sort();
    const gallery = join(ui, 'refresource', folder);
    const component = join(ui, 'data/RegionMap/maps/legacy', catalog);
    for (const dir of [gallery, component]) {
        const actual = readdirSync(dir).filter(name => /\.png$/i.test(name)).sort();
        assert.deepEqual(actual, names, dir + ': missing or unlisted map');
    }
    for (const name of names) {
        const key = catalog + '/' + name;
        const png = readFileSync(join(component, name));
        assert.ok(png.equals(readFileSync(join(gallery, name))), key + ': gallery copy differs');
        verifyPng(png, key, catalog === 'jurisdiction' && !['Taiwan.png', '全臺灣.png'].includes(name));
        digests[key] = createHash('sha256').update(png).digest('hex');
    }
}
for (const alias of ['jurisdiction/Taiwan.png', 'jurisdiction/全臺灣.png']) {
    assert.equal(digests[alias], digests['city/Taiwan.png'], alias + ': national map mismatch');
}
const manifest = JSON.parse(readFileSync(new URL('./checksums.json', import.meta.url), 'utf8'));
assert.deepEqual(Object.keys(manifest).sort(), Object.keys(digests).sort(), 'Map checksum inventory mismatch');
for (const [key, hash] of Object.entries(digests)) assert.equal(manifest[key], hash, key + ': SHA-256 mismatch');
console.log('Region map audit passed for 52 PNG pairs, 51 views, 575 markers and bilingual attributions.');
