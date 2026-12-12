// b4a-check.mjs — 提交前檢查：頁面定義靜態驗證 + 兩條專案規則（不得自製控制項、不得改 lib）。跨平台零依賴。
//   node scripts/b4a-check.mjs                 檢查工作區（改動類規則略過）
//   node scripts/b4a-check.mjs --staged        檢查暫存區（pre-commit hook 用這個）
//   node scripts/b4a-check.mjs --base <ref>    檢查 <ref>...HEAD 的改動（CI 用）
//   node scripts/b4a-check.mjs --install-hook  設定 git pre-commit hook（.githooks/pre-commit + core.hooksPath）
// 結束碼：0 通過（可有警告）、1 有錯誤、2 用法或環境錯誤。
//
// 檢查項目：
//   1. src/frontend/definitions/**/*.json：用 lib 自己的驗證器與註冊表（不另抄清單）
//      - 工具頁：validateToolPageDefinition、元件名必須已註冊（LazyComponentFactory／custom_components）
//      - 列表：validateQueryDefinition＋normalizeQueryDefinition
//      - 表單／明細：欄位名必填且不重複、fieldType 必須是 FieldResolver 認得的型別（執行期遇到未知型別只會靜默改成文字框）
//      - 工具頁的 bindings 與 events：路徑／命令 id 的每一段都要出現在載入該定義的程式裡（啟發式，見下方「限制」）
//      - 程式裡以字面字串載入、但不存在的定義名稱
//   2. 不得自製控制項：handmadeControls.include 範圍內（預設 src/frontend/pages/）不得 new lib 元件、
//      不得 createElement 控制項標籤、不得 innerHTML/outerHTML/insertAdjacentHTML、不得在字串裡寫控制項標籤
//   3. 不得改 lib：改動不得含 lib/；連結模式下腳手架的三個庫目錄必須乾淨；複本模式下 lib 內容必須與來源一致
//   4. 機制腳本（scripts/*.mjs）改動只允許「與目前腳手架範本相同」（即升級）或列在 mechanism.json 的 customized
//   5. b4a-checks.json 的 protected 清單內的檔案不得改動
//
// 限制：bindings／命令的比對是「詞有沒有出現在程式裡」，不是執行頁面算出真正的 state；
// 詞出現在別處（例如另一個物件的鍵）時會漏抓。真正的 state 檢查仍在執行期（DynamicToolRenderer.init）。
import { existsSync, readFileSync, readdirSync, lstatSync, writeFileSync, mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { spawnSync } from 'node:child_process';
import { resolveB4a } from './resolve-b4a.mjs';
import { parseB4aLock } from './b4a-lock.mjs';
import { buildDirectoryInventory, compareInventories, PUBLISHED_LIBRARIES } from './snapshot-integrity.mjs';

const scriptsDir = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(scriptsDir, '..');
const FRONTEND = 'src/frontend';
const DEFINITIONS = 'src/frontend/definitions';
const CONFIG_FILE = 'b4a-checks.json';
const DEFAULT_HANDMADE_SCOPE = ['src/frontend/pages/'];
const CONTROL_TAGS = ['input', 'button', 'select', 'textarea', 'option', 'table', 'form', 'details', 'dialog'];

// ── 參數 ──
const args = process.argv.slice(2);
const known = new Set(['--staged', '--base', '--install-hook']);
for (let i = 0; i < args.length; i++) {
    if (!known.has(args[i])) usage(`不認得的參數：${args[i]}`);
    if (args[i] === '--base') i++;
}
const staged = args.includes('--staged');
const baseIndex = args.indexOf('--base');
const baseRef = baseIndex >= 0 ? args[baseIndex + 1] : '';
if (baseIndex >= 0 && (!baseRef || baseRef.startsWith('--'))) usage('--base 需要一個 git ref');
if (staged && baseRef) usage('--staged 與 --base 只能擇一');

function usage(message) {
    console.error(message);
    console.error('用法: node scripts/b4a-check.mjs [--staged | --base <ref>] | --install-hook');
    process.exit(2);
}

function git(...gitArgs) {
    const result = spawnSync('git', ['-C', root, ...gitArgs], { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
    return { ok: result.status === 0, out: result.stdout || '', err: (result.stderr || '').trim() };
}

if (args.includes('--install-hook')) {
    if (args.length !== 1) usage('--install-hook 不能和其他參數一起用');
    installHook();
    process.exit(0);
}

function installHook() {
    if (!git('rev-parse', '--git-dir').ok) {
        console.error('這個專案不是 git repo，無法安裝 pre-commit hook。');
        process.exit(2);
    }
    const current = git('config', '--get', 'core.hooksPath').out.trim();
    if (current && current !== '.githooks') {
        console.error(`core.hooksPath 已設為 ${current}，沒有覆蓋。請在那裡的 pre-commit 加上：node scripts/b4a-check.mjs --staged`);
        process.exit(2);
    }
    const gitDir = path.resolve(root, git('rev-parse', '--git-dir').out.trim());
    const legacyHook = path.join(gitDir, 'hooks', 'pre-commit');
    if (!current && existsSync(legacyHook)) {
        console.error(`${legacyHook} 已存在；改用 .githooks 會讓它失效，沒有動它。請在那個 hook 加上：node scripts/b4a-check.mjs --staged`);
        process.exit(2);
    }
    const hookPath = path.join(root, '.githooks', 'pre-commit');
    mkdirSync(path.dirname(hookPath), { recursive: true });
    writeFileSync(hookPath, '#!/bin/sh\n# Bricks4Agent 提交前檢查（由 node scripts/b4a-check.mjs --install-hook 產生）\nexec node scripts/b4a-check.mjs --staged\n', { mode: 0o755 });
    const set = git('config', 'core.hooksPath', '.githooks');
    if (!set.ok) {
        console.error('git config core.hooksPath 失敗：' + set.err);
        process.exit(2);
    }
    console.log('已安裝：.githooks/pre-commit（core.hooksPath=.githooks）。請把 .githooks/ 一起提交。');
}

// ── 讀檔：暫存區模式讀 index，其餘讀工作區 ──
function toPosix(p) { return p.split(path.sep).join('/'); }

function listFiles(prefix) {
    if (staged) {
        const result = git('ls-files', '-z', '--cached', '--', prefix);
        return result.out.split('\0').filter(Boolean);
    }
    const start = path.join(root, prefix);
    if (!existsSync(start)) return [];
    const files = [];
    const queue = [start];
    while (queue.length) {
        const current = queue.pop();
        for (const entry of readdirSync(current, { withFileTypes: true })) {
            if (entry.name === 'node_modules' || entry.name.startsWith('.')) continue;
            const full = path.join(current, entry.name);
            if (entry.isDirectory()) queue.push(full);
            else if (entry.isFile()) files.push(toPosix(path.relative(root, full)));
        }
    }
    return files.sort();
}

function readSource(relative) {
    if (staged) {
        const result = git('show', `:${relative}`);
        return result.ok ? result.out : null;
    }
    const full = path.join(root, relative);
    return existsSync(full) ? readFileSync(full, 'utf8') : null;
}

// 改動清單：[{ status: 'A'|'M'|'D'|..., path }]；沒有比較基準時回傳 null
function changedFiles() {
    let result;
    if (staged) result = git('diff', '--cached', '--name-status', '-z', '--no-renames');
    else if (baseRef) result = git('diff', '--name-status', '-z', '--no-renames', `${baseRef}...HEAD`);
    else return null;
    if (!result.ok) {
        console.error('無法取得改動清單：' + result.err);
        process.exit(2);
    }
    const parts = result.out.split('\0').filter(Boolean);
    const changes = [];
    for (let i = 0; i + 1 < parts.length; i += 2) changes.push({ status: parts[i][0], path: parts[i + 1] });
    return changes;
}

// ── 結果收集 ──
const errors = [];
const warnings = [];
const notes = [];
const error = (where, message) => errors.push(`${where}：${message}`);
const warn = (where, message) => warnings.push(`${where}：${message}`);

// ── JS 去註解（保留字串內容），供規則與詞彙比對使用 ──
function stripComments(source) {
    let out = '';
    let i = 0;
    const templateDepth = []; // 每層 ${ 的大括號深度
    let braceDepth = 0;
    while (i < source.length) {
        const ch = source[i];
        const next = source[i + 1];
        if (ch === '/' && next === '/') {
            while (i < source.length && source[i] !== '\n') i++;
            continue;
        }
        if (ch === '/' && next === '*') {
            const end = source.indexOf('*/', i + 2);
            const stop = end < 0 ? source.length : end + 2;
            out += source.slice(i, stop).replace(/[^\n]/g, ' ');
            i = stop;
            continue;
        }
        if (ch === '\'' || ch === '"') {
            let j = i + 1;
            while (j < source.length && source[j] !== ch && source[j] !== '\n') j += source[j] === '\\' ? 2 : 1;
            out += source.slice(i, j + 1);
            i = j + 1;
            continue;
        }
        if (ch === '`' || (ch === '}' && templateDepth.length && templateDepth[templateDepth.length - 1] === braceDepth)) {
            if (ch === '}') templateDepth.pop();
            let j = i + 1;
            while (j < source.length && source[j] !== '`') {
                if (source[j] === '\\') { j += 2; continue; }
                if (source[j] === '$' && source[j + 1] === '{') { templateDepth.push(braceDepth); j += 2; break; }
                j++;
            }
            const closedTemplate = source[j] === '`';
            out += source.slice(i, closedTemplate ? j + 1 : j);
            i = closedTemplate ? j + 1 : j;
            continue;
        }
        if (ch === '{') braceDepth++;
        if (ch === '}') braceDepth--;
        out += ch;
        i++;
    }
    return out;
}

const wordsOf = (code) => new Set(code.match(/[A-Za-z_$][A-Za-z0-9_$]*/g) || []);
function lineOf(code, index) { return code.slice(0, index).split('\n').length; }

// ── 設定檔 ──
function readConfig() {
    const text = readSource(CONFIG_FILE);
    const config = { handmadeInclude: DEFAULT_HANDMADE_SCOPE, protected: [] };
    if (text === null) return config;
    let parsed;
    try { parsed = JSON.parse(text); } catch (e) { error(CONFIG_FILE, `不是合法 JSON（${e.message}）`); return config; }
    const allowedTop = new Set(['handmadeControls', 'protected']);
    for (const key of Object.keys(parsed || {})) if (!allowedTop.has(key)) error(CONFIG_FILE, `不支援的設定「${key}」`);
    const include = parsed?.handmadeControls?.include;
    if (parsed?.handmadeControls !== undefined) {
        const extra = Object.keys(parsed.handmadeControls || {}).filter((k) => k !== 'include');
        if (extra.length) error(CONFIG_FILE, `handmadeControls 不支援：${extra.join(', ')}`);
        if (!Array.isArray(include) || include.some((p) => typeof p !== 'string' || !p)) error(CONFIG_FILE, 'handmadeControls.include 必須是路徑字串陣列');
        else config.handmadeInclude = include.map((p) => p.replace(/\\/g, '/'));
    }
    if (parsed?.protected !== undefined) {
        if (!Array.isArray(parsed.protected) || parsed.protected.some((p) => typeof p !== 'string' || !p)) error(CONFIG_FILE, 'protected 必須是路徑字串陣列');
        else config.protected = parsed.protected.map((p) => p.replace(/\\/g, '/'));
    }
    return config;
}

// ── lib（只在需要時載入；用 lib 自己的驗證器與註冊表） ──
let libCache = null;
async function lib() {
    if (libCache) return libCache;
    const libRoot = path.join(root, 'lib');
    if (!existsSync(path.join(libRoot, 'ui_components', 'theme.css'))) {
        console.error('lib/ 是空的——先跑 node scripts/dev-link.mjs（連結）或 node scripts/sync-lib.mjs（複本）。');
        process.exit(2);
    }
    const load = (relative) => import(pathToFileURL(path.join(libRoot, relative)).href);
    const [tool, query, fields, factory] = await Promise.all([
        load('page-generator/ToolPageDefinition.js'),
        load('page-generator/QueryDefinitionAdapter.js'),
        load('page-generator/FieldResolver.js'),
        load('ui_components/binding/LazyComponentFactory.js'),
    ]);
    const customNames = new Set();
    const registryPath = path.join(libRoot, 'custom_components', 'registry.json');
    if (existsSync(registryPath)) {
        try {
            for (const item of JSON.parse(readFileSync(registryPath, 'utf8')).components || []) {
                if (item?.registry_name) customNames.add(item.registry_name);
            }
        } catch (e) {
            warn('lib/custom_components/registry.json', `讀不到（${e.message}），自訂元件名稱不列入已註冊`);
        }
    }
    const fieldTypes = new Set(new fields.FieldResolver()._typeMap.keys());
    libCache = {
        validateTool: tool.validateToolPageDefinition,
        validateQuery: query.validateQueryDefinition,
        normalizeQuery: query.normalizeQueryDefinition,
        isList: query.isDeclarativeListDefinition,
        isComponent: (name) => factory.LazyComponentFactory.has(name) || customNames.has(name),
        fieldTypes,
    };
    return libCache;
}

// ── 1. 定義檢查 ──
function walkToolNodes(node, visit, at = 'definition.root') {
    if (!node || typeof node !== 'object') return;
    visit(node, at);
    if (Array.isArray(node.children)) node.children.forEach((child, i) => walkToolNodes(child, visit, `${at}.children[${i}]`));
    if (Array.isArray(node.tabs)) node.tabs.forEach((tab, i) => walkToolNodes(tab?.content, visit, `${at}.tabs[${i}].content`));
}

async function checkDefinitions(frontendSources) {
    const files = listFiles(DEFINITIONS).filter((file) => file.endsWith('.json'));
    const names = new Set(files.map((file) => file.slice(DEFINITIONS.length + 1, -'.json'.length)));

    // 程式以字面字串載入、但不存在的定義（kit 慣例：loadDefinition('x')、renderDefinition(host, 'x')、definition: 'x'）
    const loadPattern = /(?:loadDefinition\(\s*|renderDefinition\(\s*(?:[^,()]|\([^()]*\))+,\s*|\bdefinition\s*:\s*)(['"])([a-z][a-z0-9./-]*)\1/g;
    for (const [file, { code }] of frontendSources) {
        for (const match of code.matchAll(loadPattern)) {
            if (!names.has(match[2])) error(`${file}:${lineOf(code, match.index)}`, `載入的定義「${match[2]}」不存在於 ${DEFINITIONS}/`);
        }
    }
    if (!files.length) return 0;
    const L = await lib();

    for (const file of files) {
        const name = file.slice(DEFINITIONS.length + 1, -'.json'.length);
        const text = readSource(file);
        let definition;
        try { definition = JSON.parse(text); } catch (e) { error(file, `不是合法 JSON（${e.message}）`); continue; }

        // 哪些程式載入這份定義（字面字串）
        const quoted = [`'${name}'`, `"${name}"`, `\`${name}\``, `${name}.json`];
        const referencing = [...frontendSources].filter(([, { code }]) => quoted.some((q) => code.includes(q)));
        if (!referencing.length) warn(file, '沒有程式以字面字串載入這份定義（可能未使用，或名稱是執行期組出來的）');

        if (definition?.type === 'tool') {
            const result = L.validateTool(definition);
            for (const message of result.errors) error(file, message);
            const scope = referencing.length ? referencing : [...frontendSources];
            const words = new Set();
            const codes = [];
            for (const [, source] of scope) { for (const w of source.words) words.add(w); codes.push(source.code); }
            const scopeLabel = referencing.length ? referencing.map(([f]) => f).join('、') : '（全部前端程式）';
            walkToolNodes(definition.root, (node, at) => {
                if (node.type === 'component' && typeof node.component === 'string' && !L.isComponent(node.component)) {
                    error(file, `${at}.component「${node.component}」不是已註冊元件（LazyComponentFactory 與 custom_components 都沒有）`);
                }
                if (node.bindings && typeof node.bindings === 'object') {
                    for (const [option, statePath] of Object.entries(node.bindings)) {
                        if (typeof statePath !== 'string') continue;
                        const missing = statePath.split('.').filter((segment) => !words.has(segment));
                        if (missing.length) error(file, `${at}.bindings.${option} 綁到「${statePath}」，但「${missing.join('、')}」沒出現在 ${scopeLabel}；state 很可能沒有這個路徑`);
                    }
                }
                if (node.events && typeof node.events === 'object') {
                    for (const [eventName, commandId] of Object.entries(node.events)) {
                        if (typeof commandId !== 'string') continue;
                        if (codes.some((code) => code.includes(`'${commandId}'`) || code.includes(`"${commandId}"`) || code.includes(`\`${commandId}\``))) continue;
                        const missing = commandId.split(/[._:-]/).filter((segment) => segment && !words.has(segment));
                        if (missing.length) error(file, `${at}.events.${eventName} 指向命令「${commandId}」，但 ${scopeLabel} 沒有註冊它（找不到「${missing.join('、')}」）`);
                    }
                }
            });
        } else if (L.isList(definition)) {
            const result = L.validateQuery(definition);
            for (const message of result.errors) error(file, message);
            if (result.valid) {
                try { L.normalizeQuery(definition); } catch (e) { error(file, `列表定義無法正規化：${e.message}`); }
            }
        } else if (definition && typeof definition === 'object' && Array.isArray(definition.fields)) {
            if (definition.page !== undefined && (typeof definition.page !== 'object' || definition.page === null)) error(file, 'page 必須是物件');
            const seen = new Set();
            definition.fields.forEach((field, index) => {
                const at = `fields[${index}]`;
                if (!field || typeof field !== 'object') { error(file, `${at} 必須是物件`); return; }
                if (typeof field.fieldName !== 'string' || !field.fieldName) error(file, `${at} 缺少 fieldName`);
                else if (seen.has(field.fieldName)) error(file, `${at}.fieldName「${field.fieldName}」重複`);
                else seen.add(field.fieldName);
                if (field.component !== undefined && field.component !== null && field.component !== '') {
                    if (typeof field.component !== 'string' || !L.isComponent(field.component)) error(file, `${at}.component「${field.component}」不是已註冊元件`);
                } else if (!L.fieldTypes.has(field.fieldType)) {
                    error(file, `${at}.fieldType「${field.fieldType}」不是 FieldResolver 認得的型別（執行期會靜默改成文字框）`);
                }
            });
        } else {
            error(file, '認不出定義格式：不是工具頁（type: "tool"）、列表（page.view: "query"/"adminList"）或表單／明細（fields 陣列）');
        }
    }
    return files.length;
}

// ── 2. 不得自製控制項 ──
async function checkHandmadeControls(frontendSources, config) {
    const inScope = [...frontendSources].filter(([file]) => config.handmadeInclude.some((prefix) => file === prefix || file.startsWith(prefix.endsWith('/') ? prefix : prefix + '/')));
    if (!inScope.length) return 0;
    const L = await lib();
    const tags = CONTROL_TAGS.join('|');
    const rules = [
        { re: /\bnew\s+([A-Z][A-Za-z0-9]*)\s*\(/g, test: (m) => L.isComponent(m[1]), msg: (m) => `直接 new ${m[1]}（lib 元件要經頁面定義產生）` },
        { re: new RegExp(`createElement\\(\\s*['"\`](${tags})['"\`]`, 'gi'), msg: (m) => `createElement('${m[1]}') 手做控制項` },
        { re: /\.(innerHTML|outerHTML)\s*[+]?=(?!=)|\binsertAdjacentHTML\s*\(/g, msg: (m) => `${m[1] || 'insertAdjacentHTML'} 寫入標記` },
        { re: new RegExp(`<(${tags})\\b`, 'gi'), msg: (m) => `字串裡有 <${m[1]}> 標籤` },
    ];
    for (const [file, { code }] of inScope) {
        for (const rule of rules) {
            for (const match of code.matchAll(rule.re)) {
                if (rule.test && !rule.test(match)) continue;
                error(`${file}:${lineOf(code, match.index)}`, `不得自製控制項：${rule.msg(match)}`);
            }
        }
    }
    return inScope.length;
}

// ── 3. 不得改 lib ──
// pre-commit hook 執行時 git 會設 GIT_DIR、GIT_INDEX_FILE 等變數指向本專案；查腳手架 repo 時必須拿掉，
// 否則 git -C <腳手架> 仍會讀本專案的 repo。
function b4aGitEnv() {
    const env = { ...process.env };
    for (const key of Object.keys(env)) {
        if (/^GIT_(DIR|INDEX_FILE|WORK_TREE|PREFIX|OBJECT_DIRECTORY|ALTERNATE_OBJECT_DIRECTORIES|COMMON_DIR|NAMESPACE|CEILING_DIRECTORIES|QUARANTINE_PATH)$/.test(key)) delete env[key];
    }
    return env;
}
function checkLibUntouched(changes) {
    if (changes) {
        for (const change of changes) {
            if (change.path === 'lib' || change.path.startsWith('lib/')) error(change.path, '改動包含 lib/（lib 是腳手架掛載點，不得提交）');
        }
    }
    const libRoot = path.join(root, 'lib');
    if (!existsSync(path.join(libRoot, 'ui_components'))) {
        warn('lib/', '不存在，略過 lib 內容檢查');
        return;
    }
    let isLink = false;
    try { isLink = lstatSync(path.join(libRoot, 'ui_components')).isSymbolicLink(); } catch { /* 視為複本 */ }
    let b4aRoot = null;
    try { ({ b4aRoot } = resolveB4a(root)); } catch { /* 下面處理 */ }
    const gitB4a = (...a) => {
        const r = spawnSync('git', ['-C', b4aRoot, ...a], { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024, env: b4aGitEnv() });
        return r.status === 0 ? (r.stdout || '') : null;
    };
    const libPaths = PUBLISHED_LIBRARIES.map((name) => `packages/javascript/browser/${name}`);
    // 與 publish.mjs 相同：腳手架嵌在上層 repo 的 packages/Bricks4Agent 時取子樹
    const embedded = b4aRoot && path.resolve(b4aRoot).toLowerCase() === path.resolve(root, '..', 'packages', 'Bricks4Agent').toLowerCase();
    const currentTree = () => (gitB4a('rev-parse', embedded ? 'HEAD:packages/Bricks4Agent' : 'HEAD^{tree}') || '').trim();

    if (isLink) {
        if (!b4aRoot) { error('lib/', '連結模式但找不到 Bricks4Agent（B4A_ROOT／.b4a-root），無法確認 lib 沒被改'); return; }
        const status = gitB4a('status', '--porcelain', '--untracked-files=all', '--', ...libPaths);
        if (status === null) { error('lib/', `無法在 ${b4aRoot} 執行 git status，無法確認 lib 沒被改`); return; }
        const dirty = status.split('\n').filter(Boolean);
        if (dirty.length) {
            const shown = dirty.slice(0, 10).map((line) => line.trim()).join('；');
            error('lib/', `連結模式下腳手架的庫目錄有 ${dirty.length} 項未提交修改（經 lib/ 改到 Bricks4Agent）：${shown}${dirty.length > 10 ? '…' : ''}。缺元件請在 Bricks4Agent 提交後 sync-lib --pin，或還原`);
        }
        const lockText = readSource('b4a.lock.json');
        if (lockText) {
            try {
                const lock = parseB4aLock(JSON.parse(lockText));
                const head = currentTree();
                if (lock.kind === 'tree' && head && head !== lock.tree) warn('b4a.lock.json', `腳手架 tree(${head.slice(0, 12)})≠ lock(${lock.tree.slice(0, 12)})；目前程式是在未釘版的 lib 上測的，publish 會拒絕`);
            } catch (e) {
                error('b4a.lock.json', e.message);
            }
        }
        return;
    }

    // 複本模式：腳手架在同一個 tree 且乾淨時，逐檔比對內容
    const syncStatePath = path.join(libRoot, '.sync-state.json');
    const syncState = existsSync(syncStatePath) ? JSON.parse(readFileSync(syncStatePath, 'utf8')) : null;
    const head = b4aRoot ? currentTree() : '';
    const clean = b4aRoot ? gitB4a('status', '--porcelain', '--untracked-files=all', '--', ...libPaths) === '' : false;
    if (!syncState || !head || syncState.tree !== head || !clean) {
        warn('lib/', '複本模式：腳手架不在 lib 同步時的 tree 或不乾淨，無法逐檔比對 lib 是否被改');
        return;
    }
    for (const name of PUBLISHED_LIBRARIES) {
        const source = buildDirectoryInventory(path.join(b4aRoot, 'packages', 'javascript', 'browser', name), name);
        const copy = buildDirectoryInventory(path.join(libRoot, name), name);
        const diff = compareInventories(source, copy);
        const differences = [...diff.missing, ...diff.extra, ...diff.changed];
        if (differences.length) error(`lib/${name}`, `與腳手架 tree ${head.slice(0, 12)} 不一致（${differences.length} 檔）：${differences.slice(0, 10).join('、')}`);
    }
}

// ── 4. 機制腳本 ＆ 5. protected ──
function checkChangedPaths(changes, config) {
    if (!changes) {
        notes.push('未指定 --staged 或 --base，略過「改動不得含 lib/、機制腳本、protected 檔案」三項。');
        return;
    }
    const mechanism = (() => { try { return JSON.parse(readSource('scripts/mechanism.json') || '{}'); } catch { return {}; } })();
    const customized = new Set(mechanism.customized || []);
    let templateScripts = null;
    try { templateScripts = path.join(resolveB4a(root).b4aRoot, 'tools', 'create-project', 'template', 'scripts'); } catch { /* 下面處理 */ }
    for (const change of changes) {
        const match = /^scripts\/([^/]+\.mjs)$/.exec(change.path);
        if (match) {
            const name = match[1];
            if (customized.has(name)) continue;
            const templateFile = templateScripts && path.join(templateScripts, name);
            const isMechanism = templateFile && existsSync(templateFile);
            if (!templateScripts) { error(change.path, '機制腳本有改動，但找不到 Bricks4Agent 範本可比對'); continue; }
            if (!isMechanism) continue; // 專案自己的腳本
            if (change.status === 'D') { error(change.path, '刪除了機制腳本'); continue; }
            const content = readSource(change.path);
            const template = readFileSync(templateFile, 'utf8');
            if (content !== null && content.replace(/\r\n/g, '\n') === template.replace(/\r\n/g, '\n')) continue; // 升級成範本版
            error(change.path, '機制腳本被改且與腳手架範本不同；要升級請用 upgrade-project.mjs，確定要自訂請列入 scripts/mechanism.json 的 customized');
        }
        if (change.path === 'scripts/mechanism.json' && customized.size > 0) warn(change.path, `機制設定有改動，customized 清單（${[...customized].join('、')}）會放寬上面的檢查，請確認是刻意的`);
        for (const protectedPath of config.protected) {
            const isDir = protectedPath.endsWith('/');
            if (isDir ? change.path.startsWith(protectedPath) : change.path === protectedPath) {
                error(change.path, `列在 ${CONFIG_FILE} 的 protected，不得改動`);
            }
        }
    }
}

// ── 主流程 ──
const mode = staged ? '暫存區' : baseRef ? `${baseRef}...HEAD` : '工作區';
console.log(`B4A 提交前檢查（${mode}）`);
const config = readConfig();
const frontendSources = new Map();
for (const file of listFiles(FRONTEND)) {
    if (!/\.(m?js)$/.test(file)) continue;
    const text = readSource(file);
    if (text === null) continue;
    const code = stripComments(text);
    frontendSources.set(file, { code, words: wordsOf(code) });
}
const changes = changedFiles();
const definitionCount = await checkDefinitions(frontendSources);
const scopeCount = await checkHandmadeControls(frontendSources, config);
checkLibUntouched(changes);
checkChangedPaths(changes, config);

for (const line of errors) console.error('✗ ' + line);
for (const line of warnings) console.warn('! ' + line);
for (const line of notes) console.log('· ' + line);
console.log(`定義 ${definitionCount} 份、自製控制項範圍 ${scopeCount} 支程式、改動 ${changes ? changes.length : '—'} 項：錯誤 ${errors.length}、警告 ${warnings.length}。`);
if (errors.length) {
    console.error(staged ? '提交已擋下。修正後重新 git add；確定要略過可用 git commit --no-verify（會留下沒檢查的提交）。' : '檢查未通過。');
    process.exit(1);
}
