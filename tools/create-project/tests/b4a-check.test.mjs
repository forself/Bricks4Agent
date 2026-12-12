// scripts/b4a-check.mjs（消費端提交前檢查）的回歸測試。
// 真 lib fixture：消費端 lib/ 連到本 repo 的三個庫（唯讀使用），定義與規則檢查都跑真正的 lib 驗證器與註冊表。
// 假腳手架 fixture：小型 git repo，用來弄髒或比對 lib 內容（不碰本 repo）。
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync, appendFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(here, '..', '..', '..');
const templateScripts = path.resolve(here, '..', 'template', 'scripts');
const browser = path.join(repoRoot, 'packages', 'javascript', 'browser');
const LIBS = ['ui_components', 'page-generator', 'custom_components'];
const node = process.execPath;
const gitEnv = { ...process.env, GIT_AUTHOR_NAME: 't', GIT_AUTHOR_EMAIL: 't@example.invalid', GIT_COMMITTER_NAME: 't', GIT_COMMITTER_EMAIL: 't@example.invalid' };

function git(cwd, ...args) {
    const result = spawnSync('git', ['-C', cwd, ...args], { encoding: 'utf8', env: gitEnv });
    assert.equal(result.status, 0, `git ${args.join(' ')}\n${result.stderr}`);
    return result.stdout;
}
function put(root, relative, content) {
    const target = path.join(root, relative);
    mkdirSync(path.dirname(target), { recursive: true });
    writeFileSync(target, content);
}
function link(target, at) {
    symlinkSync(target, at, process.platform === 'win32' ? 'junction' : 'dir');
}
function check(project, ...args) {
    const result = spawnSync(node, [path.join(project, 'scripts', 'b4a-check.mjs'), ...args], { encoding: 'utf8', env: gitEnv });
    return { status: result.status, output: (result.stdout || '') + (result.stderr || '') };
}
function copyScripts(project) {
    for (const file of ['b4a-check.mjs', 'resolve-b4a.mjs', 'b4a-lock.mjs', 'snapshot-integrity.mjs', 'sync-lib.mjs', 'mechanism.json']) {
        put(project, `scripts/${file}`, readFileSync(path.join(templateScripts, file)));
    }
}

// 本 repo 的庫目錄若有未提交修改，連結模式的「不得改 lib」會如實報錯；這時跳過期待通過的案例。
const realLibDirty = spawnSync('git', ['-C', repoRoot, 'status', '--porcelain', '--untracked-files=all', '--',
    ...LIBS.map((name) => `packages/javascript/browser/${name}`)], { encoding: 'utf8' }).stdout.trim() !== '';
const skipReal = realLibDirty && '本 repo 的 ui_components/page-generator/custom_components 有未提交修改';

const GOOD_TOOL = {
    schema_version: 1, name: 'DemoPage', type: 'tool',
    root: { type: 'group', id: 'root', children: [
        { type: 'component', id: 'title', component: 'Heading', options: { text: '', level: 2 }, bindings: { text: 'header.title' } },
        { type: 'component', id: 'save', component: 'BasicButton', options: { type: 'custom', customLabel: '儲存' }, events: { onClick: 'demo.save' } },
    ] },
};
const GOOD_PAGE = `import { renderDefinition } from '../kit.js';
// 頁面只載入定義、推 state、註冊命令
export async function render(host) {
    const state = { header: { title: '示範' } };
    return renderDefinition(host, 'demo.tool', { state, commandRegistry: { 'demo.save': () => {} } });
}
`;
const GOOD_FORM = { page: { pageName: '表單' }, fields: [{ fieldName: 'note', label: '備註', fieldType: 'textarea' }] };
const GOOD_FORM_PAGE = "export const form = () => loadDefinition('demo.form');\n";

function realFixture(t) {
    const temp = mkdtempSync(path.join(os.tmpdir(), 'b4a-check-'));
    t.after(() => rmSync(temp, { recursive: true, force: true }));
    const project = path.join(temp, 'consumer');
    copyScripts(project);
    put(project, '.gitignore', 'lib/\n.b4a-root\n');
    put(project, '.b4a-root', repoRoot);
    mkdirSync(path.join(project, 'lib'));
    for (const name of LIBS) link(path.join(browser, name), path.join(project, 'lib', name));
    put(project, 'src/frontend/definitions/demo.tool.json', JSON.stringify(GOOD_TOOL, null, 2));
    put(project, 'src/frontend/definitions/demo.form.json', JSON.stringify(GOOD_FORM, null, 2));
    put(project, 'src/frontend/pages/demo.js', GOOD_PAGE);
    put(project, 'src/frontend/pages/form.js', GOOD_FORM_PAGE);
    git(project, 'init', '-q');
    git(project, 'add', '-A');
    git(project, 'commit', '-qm', 'baseline');
    return project;
}
function editJson(project, relative, mutate) {
    const file = path.join(project, relative);
    const value = JSON.parse(readFileSync(file, 'utf8'));
    mutate(value);
    writeFileSync(file, JSON.stringify(value, null, 2));
}
function stageAll(project) { git(project, 'add', '-A'); }

test('clean definitions and pages pass in staged and working-tree mode', { skip: skipReal }, (t) => {
    const project = realFixture(t);
    const staged = check(project, '--staged');
    assert.equal(staged.status, 0, staged.output);
    const worktree = check(project);
    assert.equal(worktree.status, 0, worktree.output);
    assert.match(worktree.output, /定義 2 份/);
});

test('definition errors that otherwise surface only when the page opens are blocked', { skip: skipReal }, async (t) => {
    const cases = [
        ['unknown component', (p) => editJson(p, 'src/frontend/definitions/demo.tool.json', (d) => { d.root.children[0].component = 'FooWidget'; }), /「FooWidget」不是已註冊元件/],
        ['binding to a missing state path', (p) => editJson(p, 'src/frontend/definitions/demo.tool.json', (d) => { d.root.children[0].bindings.text = 'header.titel'; }), /綁到「header\.titel」.*「titel」/],
        ['event to an unregistered command', (p) => editJson(p, 'src/frontend/definitions/demo.tool.json', (d) => { d.root.children[1].events.onClick = 'demo.delete'; }), /命令「demo\.delete」/],
        ['tool schema violation from the lib validator', (p) => editJson(p, 'src/frontend/definitions/demo.tool.json', (d) => { d.root.children[1].id = 'title'; }), /duplicates node id/],
        ['form field type the resolver does not know', (p) => editJson(p, 'src/frontend/definitions/demo.form.json', (d) => { d.fields[0].fieldType = 'textera'; }), /「textera」不是 FieldResolver 認得的型別/],
        ['list definition without columns', (p) => put(p, 'src/frontend/definitions/demo.list.json', JSON.stringify({ page: { view: 'adminList' } })), /requires columns/],
        ['unrecognised definition shape', (p) => put(p, 'src/frontend/definitions/odd.json', '{"hello":1}'), /認不出定義格式/],
        ['invalid JSON', (p) => put(p, 'src/frontend/definitions/broken.json', '{'), /不是合法 JSON/],
        ['page loads a definition that does not exist', (p) => put(p, 'src/frontend/pages/form.js', "export const form = () => loadDefinition('demo.from');\n"), /「demo\.from」不存在/],
    ];
    for (const [name, mutate, expected] of cases) {
        await t.test(name, (tt) => {
            const project = realFixture(tt);
            mutate(project);
            stageAll(project);
            const result = check(project, '--staged');
            assert.equal(result.status, 1, result.output);
            assert.match(result.output, expected);
        });
    }
});

test('handmade controls in pages are blocked; comments are not', { skip: skipReal }, async (t) => {
    const cases = [
        ["const b = document.createElement('input');", /createElement\('input'\)/],
        ["import { BasicButton } from '../../../lib/ui_components/index.js';\nnew BasicButton({}).mount(document.body);", /直接 new BasicButton/],
        ["document.body.innerHTML = '<p>x</p>';", /innerHTML/],
        ["export const html = '<button>送出</button>';", /<button>/],
    ];
    for (const [snippet, expected] of cases) {
        await t.test(snippet.split('\n').pop(), (tt) => {
            const project = realFixture(tt);
            appendFileSync(path.join(project, 'src/frontend/pages/demo.js'), snippet + '\n');
            stageAll(project);
            const result = check(project, '--staged');
            assert.equal(result.status, 1, result.output);
            assert.match(result.output, expected);
        });
    }
    await t.test('comment mentioning <button> and new BasicButton', (tt) => {
        const project = realFixture(tt);
        appendFileSync(path.join(project, 'src/frontend/pages/demo.js'), '// 不寫 <button>，也不 new BasicButton()\n/* innerHTML = x */\nconst counts = new Map();\n');
        stageAll(project);
        const result = check(project, '--staged');
        assert.equal(result.status, 0, result.output);
    });
    await t.test('files outside the configured scope are not checked', (tt) => {
        const project = realFixture(tt);
        put(project, 'src/frontend/app.js', "const shell = document.createElement('button');\n");
        stageAll(project);
        assert.equal(check(project, '--staged').status, 0);
        put(project, 'b4a-checks.json', JSON.stringify({ handmadeControls: { include: ['src/frontend/'] } }));
        stageAll(project);
        const widened = check(project, '--staged');
        assert.equal(widened.status, 1, widened.output);
        assert.match(widened.output, /src\/frontend\/app\.js:1/);
    });
});

test('staged mode checks the index, not unstaged edits', { skip: skipReal }, (t) => {
    const project = realFixture(t);
    editJson(project, 'src/frontend/definitions/demo.tool.json', (d) => { d.root.children[0].component = 'FooWidget'; });
    assert.equal(check(project, '--staged').status, 0);
    assert.equal(check(project).status, 1);
});

test('changed-path rules: lib/, mechanism scripts and protected files', { skip: skipReal }, async (t) => {
    await t.test('force-added lib file', (tt) => {
        const project = realFixture(tt);
        put(project, 'lib/marker.txt', 'x');
        git(project, 'add', '-f', 'lib/marker.txt');
        const result = check(project, '--staged');
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /lib\/marker\.txt：改動包含 lib\//);
    });
    await t.test('mechanism script edited locally', (tt) => {
        const project = realFixture(tt);
        appendFileSync(path.join(project, 'scripts/b4a-lock.mjs'), '// local\n');
        stageAll(project);
        const result = check(project, '--staged');
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /scripts\/b4a-lock\.mjs：機制腳本被改/);
        editJson(project, 'scripts/mechanism.json', (m) => { m.customized = ['b4a-lock.mjs']; });
        stageAll(project);
        const customized = check(project, '--staged');
        assert.equal(customized.status, 0, customized.output);
        assert.match(customized.output, /機制設定有改動/);
    });
    await t.test('mechanism script deleted', (tt) => {
        const project = realFixture(tt);
        git(project, 'rm', '-q', 'scripts/sync-lib.mjs');
        const result = check(project, '--staged');
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /刪除了機制腳本/);
    });
    await t.test('protected path from b4a-checks.json', (tt) => {
        const project = realFixture(tt);
        put(project, 'b4a-checks.json', JSON.stringify({ protected: ['src/frontend/pages/form.js'] }));
        stageAll(project);
        git(project, 'commit', '-qm', 'protect');
        appendFileSync(path.join(project, 'src/frontend/pages/form.js'), '// edit\n');
        stageAll(project);
        const result = check(project, '--staged');
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /protected，不得改動/);
    });
    await t.test('base mode diffs a ref range', (tt) => {
        const project = realFixture(tt);
        appendFileSync(path.join(project, 'scripts/b4a-lock.mjs'), '// local\n');
        stageAll(project);
        git(project, 'commit', '-qm', 'edit', '--no-verify');
        const result = check(project, '--base', 'HEAD~1');
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /機制腳本被改/);
    });
});

test('installed hook blocks a bad commit and lets a clean one through', { skip: skipReal }, (t) => {
    const project = realFixture(t);
    const install = check(project, '--install-hook');
    assert.equal(install.status, 0, install.output);
    editJson(project, 'src/frontend/definitions/demo.tool.json', (d) => { d.root.children[0].component = 'FooWidget'; });
    stageAll(project);
    const bad = spawnSync('git', ['-C', project, 'commit', '-m', 'bad'], { encoding: 'utf8', env: gitEnv });
    assert.notEqual(bad.status, 0, 'commit should be rejected');
    assert.match(bad.stderr + bad.stdout, /FooWidget/);
    editJson(project, 'src/frontend/definitions/demo.tool.json', (d) => { d.root.children[0].component = 'Heading'; d.description = 'ok'; });
    stageAll(project);
    const good = spawnSync('git', ['-C', project, 'commit', '-m', 'good'], { encoding: 'utf8', env: gitEnv });
    assert.equal(good.status, 0, good.stderr + good.stdout);
    assert.equal(git(project, 'log', '-1', '--format=%s').trim(), 'good');
    const again = check(project, '--install-hook');
    assert.equal(again.status, 0, again.output);
});

test('install-hook refuses to override an existing hook setup', (t) => {
    const temp = mkdtempSync(path.join(os.tmpdir(), 'b4a-check-'));
    t.after(() => rmSync(temp, { recursive: true, force: true }));
    const project = path.join(temp, 'consumer');
    copyScripts(project);
    git(project, 'init', '-q');
    git(project, 'config', 'core.hooksPath', '.husky');
    const result = check(project, '--install-hook');
    assert.equal(result.status, 2, result.output);
    assert.match(result.output, /core\.hooksPath 已設為 \.husky/);
});

// ── 假腳手架：連結模式弄髒、複本模式內容比對 ──
function stubFixture(t, { copyMode = false } = {}) {
    const temp = mkdtempSync(path.join(os.tmpdir(), 'b4a-check-'));
    t.after(() => rmSync(temp, { recursive: true, force: true }));
    const b4a = path.join(temp, 'Bricks4Agent');
    put(b4a, 'packages/javascript/browser/ui_components/theme.css', ':root{}');
    put(b4a, 'packages/javascript/browser/ui_components/common/Thing.js', 'export const thing = 1;\n');
    put(b4a, 'packages/javascript/browser/page-generator/index.js', 'export const pg = 1;\n');
    put(b4a, 'packages/javascript/browser/custom_components/index.js', 'export const cc = 1;\n');
    put(b4a, 'README.md', 'stub\n');
    git(b4a, 'init', '-q');
    git(b4a, 'add', '-A');
    git(b4a, 'commit', '-qm', 'stub');
    const project = path.join(temp, 'consumer');
    copyScripts(project);
    put(project, '.gitignore', 'lib/\n.b4a-root\n');
    put(project, '.b4a-root', b4a);
    mkdirSync(path.join(project, 'lib'));
    for (const name of LIBS) {
        const source = path.join(b4a, 'packages/javascript/browser', name);
        if (copyMode) cpSync(source, path.join(project, 'lib', name), { recursive: true });
        else link(source, path.join(project, 'lib', name));
    }
    if (copyMode) {
        const tree = git(b4a, 'rev-parse', 'HEAD^{tree}').trim();
        put(project, 'lib/.sync-state.json', JSON.stringify({ mode: 'copy', pinned: true, tree, source: '.' }));
    }
    put(project, 'src/frontend/app.js', 'export {};\n');
    git(project, 'init', '-q');
    git(project, 'add', '-A');
    git(project, 'commit', '-qm', 'baseline');
    return { project, b4a };
}

test('link mode: edits or new files in the scaffold libraries block the commit', async (t) => {
    await t.test('clean scaffold passes', (tt) => {
        const { project } = stubFixture(tt);
        const result = check(project, '--staged');
        assert.equal(result.status, 0, result.output);
    });
    await t.test('modified library file', (tt) => {
        const { project, b4a } = stubFixture(tt);
        appendFileSync(path.join(b4a, 'packages/javascript/browser/ui_components/common/Thing.js'), '// edit\n');
        const result = check(project, '--staged');
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /M packages\/javascript\/browser\/ui_components\/common\/Thing\.js/);
    });
    await t.test('new untracked component file', (tt) => {
        const { project, b4a } = stubFixture(tt);
        put(b4a, 'packages/javascript/browser/ui_components/common/New/New.js', 'export class New {}\n');
        const result = check(project, '--staged');
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /\?\? packages\/javascript\/browser\/ui_components\/common\/New\/New\.js/);
    });
    await t.test('changes elsewhere in the scaffold repo are not lib edits', (tt) => {
        const { project, b4a } = stubFixture(tt);
        appendFileSync(path.join(b4a, 'README.md'), 'more\n');
        const result = check(project, '--staged');
        assert.equal(result.status, 0, result.output);
    });
});

test('copy mode: a lib copy that differs from its synced tree is blocked', async (t) => {
    await t.test('identical copy passes', (tt) => {
        const { project } = stubFixture(tt, { copyMode: true });
        const result = check(project, '--staged');
        assert.equal(result.status, 0, result.output);
    });
    await t.test('edited copy', (tt) => {
        const { project } = stubFixture(tt, { copyMode: true });
        appendFileSync(path.join(project, 'lib/ui_components/common/Thing.js'), '// edit\n');
        const result = check(project, '--staged');
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /lib\/ui_components：與腳手架 tree .* 不一致（1 檔）：common\/Thing\.js/);
    });
});
