// Cartography drawn at 400 × 300 logical units, the public marker coordinate system.
import assert from 'node:assert/strict';
import { createCanvas, GlobalFonts } from '@napi-rs/canvas';
import { labels } from './sources.mjs';

const font = 'Noto Sans TC';
const ink = '#15394b', teal = '#087270', navy = '#245482';
const washes = ['#8dd5c2', '#f6cd92', '#a6c5ed', '#d1bcdf', '#f1ad98', '#bdd68a', '#9edce2'];
const seq = i => String(i + 1).padStart(2, '0');
const dist = (a, b) => Math.hypot(a[0] - b[0], a[1] - b[1]);
const intersects = (a, b, margin = 0) => a.x < b.x + b.w + margin && b.x < a.x + a.w + margin &&
    a.y < b.y + b.h + margin && b.y < a.y + a.h + margin;

function slot(m, i) {
    const right = m.right != null;
    const at = right ? 400 - m.right : m.left;
    const x = right ? at - 71 : at - 48;
    const y = Math.min(m.top + 9, 288.5) - 11;
    return { x, y, w: right ? 86 : 77, h: 22, i, split: right ? at - 25 : at - 3 };
}

// Place the header and source key in free strips, including the split sheets
// where some counters occupy the top and bottom centre of the image.
function freeStrip(cards, width, top) {
    const h = top ? 17 : 12;
    for (const margin of [4, 1]) {
        for (let shift = 0; shift < 80; shift++) {
            const y = top ? 4 + shift : 296 - h - shift;
            for (let dx = 0; dx <= 200 - width / 2 - 2; dx += 2) {
                for (const sign of [-1, 1]) {
                    const box = { x: 200 - width / 2 + dx * sign, y, w: width, h };
                    if (!cards.some(c => intersects(c, box, margin))) return box;
                }
            }
        }
    }
    throw new Error('Missing space for source key');
}

// Largest unobstructed projected rectangle for this sheet's aspect ratio.
function findFrame(ratio, obstacles) {
    const xs = new Set([4]), ys = new Set([4]);
    for (const b of obstacles) {
        xs.add(b.x + b.w + 5);
        ys.add(b.y + b.h + 5);
    }
    let best, score = -Infinity;
    for (const x of xs) for (const y of ys) {
        if (x > 326 || y > 231) continue;
        let lo = 0, hi = Math.min(296 - y, (396 - x) / ratio);
        for (let n = 0; n < 12; n++) {
            const h = (lo + hi) / 2;
            if (obstacles.some(b => intersects(b, { x, y, w: ratio * h, h }, 4))) hi = h;
            else lo = h;
        }
        if (!lo) continue;
        const h = lo, w = h * ratio;
        const rect = { x, y, w, h };
        for (const [field, centre, length] of [['x', 200, w], ['y', 150, h]]) {
            const target = centre - length / 2;
            while (rect[field] + 1 < target) {
                if (obstacles.some(b => intersects(b, { ...rect, [field]: rect[field] + 1 }, 4))) break;
                rect[field]++;
            }
        }
        const value = Math.sqrt(w * h) - 0.12 * dist([rect.x + w / 2, rect.y + h / 2], [200, 150]);
        if (value > score) { score = value; best = rect; }
    }
    assert(best);
    return best;
}

function projected(features, obstacles, frame) {
    let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
    for (const f of features) for (const ring of f.rings) for (const [x, y] of ring) {
        x0 = Math.min(x0, x); y0 = Math.min(y0, y);
        x1 = Math.max(x1, x); y1 = Math.max(y1, y);
    }
    const { x, y, w, h } = frame ?? findFrame((x1 - x0) / (y1 - y0), obstacles);
    const scale = Math.min(w / (x1 - x0), h / (y1 - y0));
    const ox = x + w / 2 - scale * (x0 + x1) / 2, oy = y + h / 2 - scale * (y0 + y1) / 2;
    return p => [ox + p[0] * scale, oy + p[1] * scale];
}

function showGeometry(ctx, groups, convert, isPolice, overview, offset = 0) {
    ctx.lineJoin = 'round';
    ctx.lineCap = 'round';
    // A collection may contain many adjoining towns. Suppress interior seams
    // within a county in the overview by drawing their fills together.
    for (const [i, group] of groups.entries()) {
        ctx.beginPath();
        for (const f of group) for (const ring of f.rings) {
            let last;
            for (const pt of ring) {
                const p = convert(pt);
                if (last && Math.abs(p[0] - last[0]) + Math.abs(p[1] - last[1]) < .085) continue;
                if (last) ctx.lineTo(...p);
                else ctx.moveTo(...p);
                last = p;
            }
            ctx.closePath();
        }
        const color = isPolice ? ['#c9deee', '#b6dcd6', '#cde6d3', '#accbe8'][(i + offset) % 4] : washes[(i + offset) % washes.length];
        ctx.strokeStyle = overview ? '#f8fafc' : '#517c8a';
        ctx.lineWidth = overview ? 1.3 : 1.28;
        ctx.stroke();
        ctx.fillStyle = color;
        ctx.fill();
        ctx.strokeStyle = overview ? color : '#ffffff';
        ctx.lineWidth = overview ? .34 : .6;
        ctx.stroke();
    }
}

// Prefer the pole of inaccessibility in each polygon. Where circles crowd one
// another, move just the number and retain a leader to the true point.
function placeNumbers(points, obstacles, radius, police, offset) {
    const placed = [], result = [];
    const density = p => points.filter(q => dist(p, q) < 2.7 * radius).length;
    const order = points.map((point, i) => ({ point, i, priority: density(point) }))
        .sort((a, b) => b.priority - a.priority || a.i - b.i);
    for (const { point, i } of order) {
        let best, score = Infinity;
        for (let d = police || offset.has(i) ? radius + 4.3 : 0; d < 95 && d < score + 1; d += d ? 1 : radius + 4.3) {
            for (let j = 0; j < (d ? 36 : 1); j++) {
                const angle = Math.PI * j / 18;
                const x = point[0] + d * Math.cos(angle), y = point[1] + d * Math.sin(angle);
                const box = { x: x - radius, y: y - radius, w: radius * 2, h: radius * 2 };
                if (x < radius + 2 || x > 398 - radius || y < radius + 2 || y > 298 - radius) continue;
                if (obstacles.some(o => intersects(box, o, 1.4))) continue;
                if (placed.some(q => dist([x, y], q) < 2 * radius + 1.7)) continue;
                if (points.some(q => q !== point && dist([x, y], q) < radius + 2.25)) continue;
                // Penalize leader lines through existing badges or unrelated offices.
                let penalty = 0;
                for (let k = 3; k < d - radius; k += 3) {
                    const s = [point[0] + k * Math.cos(angle), point[1] + k * Math.sin(angle)];
                    if (placed.some(q => dist(s, q) < radius + .9)) penalty += 7;
                    if (points.some(q => q !== point && dist(s, q) < 2.3)) penalty += 5;
                }
                if (d + penalty < score) { best = [x, y]; score = d + penalty; }
            }
        }
        assert(best, 'Unable to place marker ' + i);
        placed.push(best);
        result[i] = best;
    }
    return result;
}

function box(ctx, rect, radius, fill, line) {
    ctx.beginPath();
    ctx.roundRect(rect.x, rect.y, rect.w, rect.h, radius);
    ctx.fillStyle = fill;
    ctx.fill();
    if (line) { ctx.strokeStyle = line; ctx.lineWidth = .55; ctx.stroke(); }
}

function caption(ctx, label, x, y, size, color, width, weight = 600) {
    ctx.font = weight + ' ' + size + 'px "' + font + '"';
    ctx.textAlign = 'center';
    ctx.textBaseline = 'alphabetic';
    ctx.fillStyle = color;
    const metrics = ctx.measureText(label);
    assert(metrics.width > 0 && metrics.width <= size * label.length * 1.2, 'Invalid font metrics: ' + label);
    const baseline = y + (metrics.actualBoundingBoxAscent - metrics.actualBoundingBoxDescent) / 2;
    ctx.fillText(label, x, baseline, width);
    ctx.strokeStyle = color;
    ctx.lineWidth = .13;
    ctx.strokeText(label, x, baseline, width);
}

function circle(ctx, center, radius, color, stroke, weight) {
    ctx.beginPath();
    ctx.arc(...center, radius, 0, 2 * Math.PI);
    ctx.fillStyle = color;
    ctx.fill();
    if (stroke) { ctx.strokeStyle = stroke; ctx.lineWidth = weight; ctx.stroke(); }
}

function drawIndex(ctx, points, obstacles, police, overview, names) {
    const radius = overview ? 6.4 : points.length >= 17 ? 6.9 : 7.3;
    const smallIslands = ['琉球鄉', '綠島鄉', '蘭嶼鄉', '七美鄉', '望安鄉', '烏坵鄉', '烈嶼鄉'];
    const offset = new Set(names.flatMap((name, i) => smallIslands.includes(name) ? [i] : []));
    const centers = placeNumbers(points, obstacles, radius, police, offset);
    for (const [i, p] of points.entries()) {
        if (dist(p, centers[i]) < 1) continue;
        ctx.beginPath();
        ctx.moveTo(...p);
        ctx.lineTo(...centers[i]);
        ctx.strokeStyle = 'white'; ctx.lineWidth = 1.9; ctx.stroke();
        ctx.strokeStyle = ink; ctx.lineWidth = .76; ctx.stroke();
    }
    for (const [i, p] of points.entries()) {
        if (dist(p, centers[i]) >= 1) circle(ctx, p, police ? 2.24 : 1.65, police ? '#d14522' : ink, 'white', .6);
    }
    centers.forEach((p, i) => {
        circle(ctx, p, radius, police ? navy : ink, 'white', .85);
        caption(ctx, seq(i), p[0], p[1], radius * 1.22, 'white', radius * 1.61, 700);
    });
}

function drawSlot(ctx, r, label, police) {
    const y = r.y + r.h / 2;
    box(ctx, r, 4.1, '#f3f7fa', '#a8c1cb');
    box(ctx, { x: r.x + .4, y: r.y + .4, w: r.split - r.x - .4, h: r.h - .8 }, 3.7, 'white');
    const color = police ? navy : teal;
    box(ctx, { x: r.x + 2.1, y: y - 7.5, w: 14, h: 15 }, 3, color);
    caption(ctx, seq(r.i), r.x + 9, y, 8.75, 'white', 12, 700);
    const start = r.x + 17.5, w = r.split - start - 1.25;
    const split = label.endsWith('分局') ? label.length - 2 : 2;
    const lines = !police ? [label] : [label.slice(0, split), label.slice(split)];
    lines.forEach((s, j) => caption(ctx, s, start + w / 2, y + (lines.length === 1 ? 0 : (j - .5) * 9.8),
        lines.length === 1 ? 10 : 9.45, ink, w));
}

function drawTitle(ctx, frame, label, color, size) {
    box(ctx, frame, frame.h / 2, '#f5f9fa', '#c9dbe1');
    caption(ctx, label, frame.x + frame.w / 2, frame.y + frame.h / 2, size, color, frame.w - 8);
}

// A detailed urban window avoids folding several nearby office points into a
// single symbol. All extent values below are map frames, never office locations.
const details = {
    '高雄市': { extent: [171, 2494, 190, 2516], panel: [6, 42, 146, 119], main: [160, 29, 144, 127] },
    '新北市': { extent: [288, 2760, 309, 2778], panel: [9, 63, 143, 88], main: [249, 64, 146, 191] },
    '臺中市': { extent: [207, 2661, 227, 2678], panel: [107, 154, 180, 93], main: [85, 29, 217, 113] }
};
function frame([x, y, w, h]) { return { x, y, w, h }; }

function urbanDetail(ctx, county, features, stations) {
    const { extent, panel, main } = details[county];
    const [west, south, east, north] = extent.map(n => n * 1000);
    const bounds = frame(panel);
    const convert = projected(features, [], frame(main));
    const groups = features.map(f => [f]);
    showGeometry(ctx, groups, convert, true, false);
    const [a, b] = convert([west, -north]), [u, v] = convert([east, -south]);
    ctx.save();
    ctx.strokeStyle = navy;
    ctx.lineWidth = .85;
    ctx.setLineDash([2.4, 1.4]);
    ctx.strokeRect(a, b, u - a, v - b);
    ctx.restore();
    const scale = Math.min((bounds.w - 10) / (east - west), (bounds.h - 6) / (north - south));
    const zoom = ([x, y]) => [
        bounds.x + bounds.w / 2 + (x - (east + west) / 2) * scale,
        bounds.y + bounds.h / 2 + (y + (north + south) / 2) * scale
    ];
    ctx.save();
    box(ctx, bounds, 5, '#f2f8fc', '#739bb7');
    ctx.clip();
    showGeometry(ctx, groups, zoom, true, false);
    ctx.restore();
    drawTitle(ctx, { x: bounds.x + 1, y: bounds.y + 1, w: 40, h: 12 }, '市區放大', navy, 7.4);
    return stations.map(p => (p[0] >= west && p[0] <= east && -p[1] >= south && -p[1] <= north ? zoom : convert)(p));
}

function matsuPanels(ctx, districts, names, stations, isPolice) {
    const panels = {
        '南竿鄉': [31, 55, 158, 92], '北竿鄉': [211, 55, 158, 92],
        '莒光鄉': [31, 157, 158, 92], '東引鄉': [211, 157, 158, 92]
    };
    const converters = {};
    for (const [i, [town, panel]] of Object.entries(panels).entries()) {
        const f = districts[town];
        const local = { ...f, rings: f.rings.filter(r => dist(r[0], f.point) < 5500) };
        const { x, y, w, h } = frame(panel);
        const convert = projected([local], [], { x: x + 7, y: y + 7, w: w - 14, h: h - 14 });
        box(ctx, frame(panel), 6, '#f4fafb', '#d0e0e4');
        showGeometry(ctx, [[local]], convert, isPolice, false, i);
        converters[town] = convert;
    }
    return names.map((name, i) => {
        const town = name.startsWith('東莒') ? '莒光鄉' : name.slice(0, 2) + '鄉';
        return converters[town](isPolice ? stations[i] : districts[town].point);
    });
}

function localSheet(f) {
    // The remote islets south of Lieyu fall outside the Greater Kinmen panel.
    return f.town === '烈嶼鄉' ? { ...f, rings: f.rings.filter(r => r[0][1] < -2690000) } : f;
}

function sheetInfo(image, catalog) {
    if (image === 'Taiwan.png') return { overview: true, names: labels.overview, heading: '臺灣  ·  縣市索引' };
    const [, stem, sheet] = /^(\w+?)([12]?)\.png$/.exec(image);
    const { county, towns, police } = labels.counties[stem];
    const isPolice = catalog === 'jurisdiction';
    return {
        county, isPolice, names: isPolice ? police : towns[(Number(sheet) || 1) - 1],
        heading: county + (isPolice ? '  ·  警察機關位置' : '  ·  行政區') + (sheet ? '  ' + sheet + '/2' : '')
    };
}

export function draw({ image, markers }, catalog, { boundaries, police }, width, height) {
    assert(GlobalFonts.families.some(f => f.family === font), 'Install Noto Sans TC before rendering.');
    const canvas = createCanvas(width, height);
    const ctx = canvas.getContext('2d');
    const scale = Math.max(width / 400, height / 300);
    ctx.translate((width - 400 * scale) / 2, (height - 300 * scale) / 2);
    ctx.scale(scale, scale);
    const { county, isPolice, names, heading, overview } = sheetInfo(image, catalog);
    assert.equal(markers.length, names.length, image);
    const cards = markers.map(slot);
    for (const c of cards) assert(!cards.some(b => b !== c && intersects(b, c)), 'Counter overlap: ' + image);
    const header = freeStrip(cards, isPolice ? 111 : 96, true);
    const credit = freeStrip(cards, isPolice ? 153 : 119, false);
    const obstacles = [...cards, header, credit];
    const points = [];
    if (overview) {
        const islands = new Map([
            ['連江縣', { x: 10, y: 113, w: 59, h: 37 }],
            ['金門縣', { x: 10, y: 158, w: 59, h: 37 }],
            ['澎湖縣', { x: 94, y: 106, w: 59, h: 30 }]
        ]);
        const groups = names.map(n => Object.values(boundaries[n]));
        const mainland = groups.filter(g => !islands.has(g[0].county));
        const main = projected(mainland.flat(), obstacles, { x: 174, y: 26, w: 131, h: 249 });
        const sheets = groups.map((group, i) => {
            const name = names[i], panel = islands.get(name);
            const features = panel && name === '金門縣' ? group.filter(t => t.town !== '烏坵鄉').map(localSheet) : group;
            const convert = panel ? projected(features, [], { ...panel, x: panel.x + 13, w: panel.w - 14 }) : main;
            if (panel) box(ctx, { x: panel.x - 3, y: panel.y - 2, w: panel.w + 6, h: panel.h + 4 }, 4, '#f4fafb', '#d7e6e8');
            points.push(convert(features.reduce((a, b) => a.area > b.area ? a : b).point));
            return { convert, features };
        });
        for (const [i, { convert, features }] of sheets.entries()) {
            showGeometry(ctx, [features], convert, false, true, i);
        }
        // Keep the small island silhouettes unobscured in their independent panels.
        for (const [name, panel] of islands) {
            const i = names.indexOf(name);
            points[i] = [panel.x + 5, panel.y + panel.h / 2];
        }
    } else if (county === '連江縣') {
        points.push(...matsuPanels(ctx, boundaries[county], names, police[county], isPolice));
    } else if (isPolice && details[county]) {
        points.push(...urbanDetail(ctx, county, Object.values(boundaries[county]), police[county]));
    } else {
        const districts = boundaries[county];
        const features = isPolice ? Object.values(districts) : names.map(n => districts[n]);
        const inset = county === '金門縣' ? features.find(t => t.town === '烏坵鄉') : null;
        const main = features.filter(f => f !== inset).map(localSheet);
        const convert = projected(main, obstacles);
        showGeometry(ctx, main.map(f => [f]), convert, isPolice, false);
        if (isPolice) points.push(...police[county].map(convert));
        else points.push(...features.map(f => convert(f.point)));
        if (inset && !isPolice) {
            const frame = { x: 313, y: 47, w: 58, h: 45 };
            box(ctx, frame, 4, '#f4fafb', '#d7e6e8');
            const insetView = projected([inset], [], { x: frame.x + 4, y: frame.y + 4, w: frame.w - 8, h: frame.h - 8 });
            showGeometry(ctx, [[inset]], insetView, false, false);
            points[features.indexOf(inset)] = insetView(inset.point);
        }
    }
    for (const [i, [x, y]] of points.entries()) {
        assert(x >= 0 && y >= 0 && x <= 400 && y <= 300, image + ' ' + names[i] + ' point out of bounds');
        assert(!obstacles.some(o => intersects({ x, y, w: 0, h: 0 }, o)), image + ' hidden point ' + names[i]);
    }
    drawIndex(ctx, points, obstacles, isPolice, overview, names);
    cards.forEach(c => drawSlot(ctx, c, names[c.i], isPolice));
    drawTitle(ctx, header, heading + (county === '連江縣' ? ' 分圖' : ''), isPolice ? navy : teal, 10.5);
    drawTitle(ctx, credit, isPolice ? '行政區界 · 國土測繪中心 2025 / 警政署 2026 · OGDL 1.0' :
        '國土測繪中心 2025 · OGDL 1.0', ink, 7.25);
    return canvas.toBuffer('image/png');
}
