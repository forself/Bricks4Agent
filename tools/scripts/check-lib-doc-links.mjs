// check-lib-doc-links.mjs — 發佈快照內文件的連結必須留在 lib 內。
//
// tools/create-project 的 publish.mjs 會把 ui_components、page-generator、custom_components
// 三個目錄原樣複製進 consumer 的 dist/lib/，再由 verify-sealed.mjs 檢查封閉性。這三個目錄裡的
// .html 文件若有相對連結指到目錄外(例如 ../../../../AGENT-UI-GUIDE.html)，任何 consumer 都會
// 發佈失敗。.html 是由同名 .md 重新產生的雙生檔，所以兩者都要檢查：只修 .html、不修 .md，
// 下次重新產生 HTML 就會把錯的連結帶回來(8911b90 修過、4717e63 重新產生時帶回)。
//
// 規則(.md 與 .html 相同)：
//   - 相對連結解析後必須落在三個 lib 目錄之一，且目標存在；
//   - 不得使用根絕對路徑(/…)；
//   - 外部協定(https:、mailto: 等)與錨點不檢查；.md 的 fenced code 與 inline code 不算連結。
//
// 用法：node tools/scripts/check-lib-doc-links.mjs [browserRoot]
//   browserRoot 預設為 packages/javascript/browser。違規時結束碼 1。
import { existsSync, readFileSync, readdirSync, statSync } from 'node:fs';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

export const PUBLISHED_LIBS = ['ui_components', 'page-generator', 'custom_components'];

const EXTERNAL = /^(?:[a-z][a-z0-9+.-]*:|#)/i;   // https:、mailto:、data:、錨點…

function* walk(directory) {
    for (const name of readdirSync(directory)) {
        if (name === 'node_modules') continue;
        const full = path.join(directory, name);
        if (statSync(full).isDirectory()) yield* walk(full);
        else yield full;
    }
}

function stripMarkdownCode(text) {
    // fenced code(``` 或 ~~~)與 inline code 內的路徑是範例，不是連結。
    const kept = [];
    let fence = null;
    for (const line of text.split(/\r?\n/)) {
        const marker = line.match(/^[ \t]*(`{3,}|~{3,})/);
        if (fence) {
            if (marker && marker[1][0] === fence[0] && marker[1].length >= fence.length && /^[ \t]*[`~]+[ \t]*$/.test(line)) fence = null;
            kept.push('');
            continue;
        }
        if (marker) { fence = marker[1]; kept.push(''); continue; }
        kept.push(line);
    }
    return kept.join('\n').replace(/(`+)[^`]*?\1/g, '');
}

export function extractDocLinks(file, text) {
    const links = [];
    if (file.endsWith('.md')) {
        const prose = stripMarkdownCode(text);
        for (const m of prose.matchAll(/\]\(\s*<([^>]+)>[^)]*\)|\]\(\s*([^)\s]+)[^)]*\)/g)) links.push(m[1] ?? m[2]);
        for (const m of prose.matchAll(/^[ \t]{0,3}\[[^\]]+\]:[ \t]*<?([^\s>]+)>?/gm)) links.push(m[1]);
        // Markdown 內直接寫的 HTML 標籤(不在 code 內)
        for (const m of prose.matchAll(/<[a-z][^>]*?\s(?:src|href)\s*=\s*["']([^"']+)["']/gi)) links.push(m[1]);
    } else if (file.endsWith('.html')) {
        for (const m of text.matchAll(/(?:src|href)\s*=\s*["']([^"']+)["']/g)) links.push(m[1]);
    }
    return links;
}

export function checkLibDocLinks(browserRoot) {
    const roots = PUBLISHED_LIBS.map((name) => path.resolve(browserRoot, name)).filter((root) => existsSync(root));
    const inside = (target) => roots.some((root) => target === root || target.startsWith(root + path.sep));
    const violations = [];
    let files = 0;
    let links = 0;
    for (const root of roots) {
        for (const file of walk(root)) {
            if (!/\.(md|html)$/i.test(file)) continue;
            files++;
            const relative = path.relative(browserRoot, file).split(path.sep).join('/');
            for (const link of extractDocLinks(file, readFileSync(file, 'utf8'))) {
                if (!link || EXTERNAL.test(link) || link.includes('${')) continue;
                links++;
                if (link.startsWith('/')) { violations.push(`[根絕對路徑] ${relative} → ${link}`); continue; }
                let target;
                try { target = path.resolve(path.dirname(file), decodeURI(link.split('#')[0].split('?')[0])); }
                catch { target = path.resolve(path.dirname(file), link.split('#')[0].split('?')[0]); }
                if (!inside(target)) violations.push(`[逃出 lib] ${relative} → ${link}`);
                else if (!existsSync(target)) violations.push(`[目標不存在] ${relative} → ${link}`);
            }
        }
    }
    return { files, links, violations };
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
    const browserRoot = path.resolve(process.argv[2] || path.join(repoRoot, 'packages', 'javascript', 'browser'));
    const { files, links, violations } = checkLibDocLinks(browserRoot);
    console.log(`lib 文件連結檢查：掃 ${files} 份 .md/.html、${links} 個相對連結`);
    if (violations.length) {
        console.error(`\n違規 ${violations.length} 項(這些文件會被複製進 consumer 的 dist/lib/，連結必須留在 lib 內)：`);
        for (const violation of violations) console.error('  ' + violation);
        console.error('\n修正 .md 原文，再同步修正或重新產生同名 .html；只改 .html 會在下次重新產生時被覆蓋。');
        process.exit(1);
    }
    console.log('lib 文件連結全部留在 lib 內。');
}
