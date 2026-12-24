// Only the pinned government data files supply geometry and police station points.
// This build tool never reads an existing PNG. Projection uses GRS80 / TWD97 TM2 zone 121.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import proj4 from 'proj4';
import polylabel from 'polylabel';

export const labels = JSON.parse(readFileSync(new URL('./labels.json', import.meta.url), 'utf8'));
const hashes = {
    'TOWN_MOI_1140318.dbf': 'f73fb4c96987ad365fb799883c23a9087243957dc5ab7b48fe9c5bc5970a092a',
    'TOWN_MOI_1140318.shp': 'b15d8d32c81783a223326d6beb1e92ebf0d1d9784c08963e16c3e2ff42c1a43b',
    'PoliceAddress1_1151204.csv': '5ab1f52b68bde5dc0447c5cc3df280de7919a222557d46a4dfbf6445211160af'
};

const projection = proj4('+proj=longlat +ellps=GRS80',
    '+proj=tmerc +lat_0=0 +lon_0=121 +k=0.9999 +x_0=250000 +y_0=0 +ellps=GRS80 +units=m');

function area(ring) {
    let sum = 0;
    for (let i = 1; i < ring.length; i++) {
        const [x, y] = ring[i - 1], [u, v] = ring[i];
        sum += x * v - y * u;
    }
    return sum / 2;
}

// ESRI Polygon records with a UTF-8 dBASE table. The header and row count
// checks deliberately reject other input formats and future schema changes.
function townFeatures(shp, dbf) {
    const names = {};
    assert.equal(shp.readInt32LE(32), 5);
    assert.equal(dbf.readUInt16LE(8), 257);
    assert.equal(dbf.readUInt16LE(10), 95);
    assert.equal(dbf.readUInt32LE(4), 368);
    let row = 0;
    for (let start = 100; start < shp.length;) {
        const pos = start + 8;
        assert.equal(shp.readInt32LE(pos), 5);
        const offset = 257 + row++ * 95;
        const county = dbf.toString('utf8', offset + 21, offset + 33).trim();
        const town = dbf.toString('utf8', offset + 33, offset + 45).trim();
        const n = shp.readUInt32LE(pos + 36);
        const parts = Array.from({ length: n }, (_, i) => shp.readUInt32LE(pos + 44 + i * 4));
        parts.push(shp.readUInt32LE(pos + 40));
        const rings = [];
        for (let i = 0; i < n; i++) {
            const ring = [];
            for (let k = parts[i]; k < parts[i + 1]; k++) {
                const j = pos + 44 + 4 * n + 16 * k;
                const lon = shp.readDoubleLE(j), lat = shp.readDoubleLE(j + 8);
                // Keep the local sheet focused. Omit remote islets outside the
                // main frames (e.g. near the South China Sea and NE offshore).
                if (k === parts[i] && (lat < 21.6 || lon > 122.05 || (county === '基隆市' && lat > 25.25))) break;
                const [x, y] = projection.forward([lon, lat]);
                ring.push([x, -y]);
            }
            if (ring.length) rings.push(ring);
        }
        const districts = names[county] ??= {};
        assert(!districts[town]);
        const outer = rings.filter(r => area(r) > 0).sort((a, b) => area(b) - area(a))[0];
        assert(outer, county + town);
        const point = polylabel([outer, ...rings.filter(r => area(r) < 0)], 15);
        districts[town] = { town, county, rings, point, area: area(outer) };
        start = pos + shp.readUInt32BE(start + 4) * 2;
    }
    assert.equal(row, 368);
    return names;
}

function contains(ring, [x, y]) {
    let inside = false;
    for (let i = 1; i < ring.length; i++) {
        const [x1, y1] = ring[i - 1], [x2, y2] = ring[i];
        if ((y1 > y) !== (y2 > y) && x < x1 + (y - y1) * (x2 - x1) / (y2 - y1)) inside = !inside;
    }
    return inside;
}

export function readGovernmentData(source) {
    const [dbf, shp, csv] = Object.entries(hashes).map(([file, hash]) => {
        const bytes = readFileSync(join(source, file));
        assert.equal(createHash('sha256').update(bytes).digest('hex'), hash, file);
        return bytes;
    });
    const boundaries = townFeatures(shp, dbf);
    assert.deepEqual(Object.keys(boundaries).sort(), [...labels.overview].sort());
    const offices = csv.toString('utf8').split(/\r?\n/).slice(1)
        .filter(line => /^(?:[^,]+分局|[^,]+警察所|東莒派出所),/.test(line)).map(line => {
            const fields = line.split(',');
            assert.equal(fields.length, 7);
            return { name: fields[0], point: [Number(fields[5]), -Number(fields[6])] };
        });
    const police = {};
    for (const { county, towns, police: roster } of Object.values(labels.counties)) {
        const regions = boundaries[county];
        assert.deepEqual(towns.flat().sort(), Object.keys(regions).sort(), county);
        for (const feature of Object.values(regions)) assert(containsLargest(feature), county + feature.town);
        // Names like 第一分局 recur. Match using the office coordinates in the
        // county's polygons, not legacy codes or the address prefix.
        police[county] = roster.map(name => {
            const matches = offices.filter(p => name === p.name &&
                Object.values(regions).some(t => t.rings.filter(r => contains(r, p.point)).length % 2));
            assert.equal(matches.length, 1, county + name);
            return matches[0].point;
        });
    }
    assert.equal(Object.values(police).flat().length, 163);
    return { boundaries, police };
}

function containsLargest({ rings, point }) {
    return rings.filter(r => contains(r, point)).length % 2 === 1;
}
