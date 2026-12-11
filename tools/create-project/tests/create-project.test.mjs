import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, lstatSync, mkdtempSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const generator = path.resolve(here, '..', 'create-project.mjs');
const template = path.resolve(here, '..', 'template');
const b4aRoot = path.resolve(here, '..', '..', '..');
const node = process.execPath;

function create(dest, args = []) {
    return spawnSync(node, [generator, '--name', 'fixture-app', '--dest', dest, '--no-git', ...args], { encoding: 'utf8' });
}

// 相對路徑清單(檔案);不追進連結,lib/ 下的 junction 只算一個項目
function listFiles(root, base = root) {
    const found = [];
    for (const entry of readdirSync(root, { withFileTypes: true })) {
        const full = path.join(root, entry.name);
        if (entry.isDirectory() && !lstatSync(full).isSymbolicLink()) found.push(...listFiles(full, base));
        else found.push(path.relative(base, full).replaceAll('\\', '/'));
    }
    return found.sort();
}

// 先拆連結再刪:lib/ 下的 junction 指向真正的腳手架,刪除不能追進去
function cleanup(temp, project) {
    const devLink = path.join(project, 'scripts', 'dev-link.mjs');
    if (existsSync(devLink)) spawnSync(node, [devLink, '--unlink'], { encoding: 'utf8' });
    rmSync(temp, { recursive: true, force: true });
}

test('generator fills an existing empty destination with the whole template and links lib/', () => {
    const temp = mkdtempSync(path.join(os.tmpdir(), 'b4a-publish-create-'));
    const project = path.join(temp, 'fixture-app');
    mkdirSync(project);   // 已存在的空目的地(產生器允許;也是先建資料夾再跑產生器的常見情境)
    try {
        const result = create(project);
        assert.equal(result.status, 0, result.stderr + result.stdout);

        const expected = listFiles(template).map((file) => (file === 'gitignore' ? '.gitignore' : file));
        const delivered = listFiles(project).filter((file) => file !== '.b4a-root' && !file.startsWith('lib/'));
        assert.deepEqual(delivered, expected.sort(), 'every template file must reach the project, with gitignore renamed');

        assert.equal(readFileSync(path.join(project, '.b4a-root'), 'utf8').trim(), b4aRoot);
        for (const file of delivered.filter((name) => /\.(mjs|js|html|css|md)$/.test(name))) {
            assert.doesNotMatch(readFileSync(path.join(project, file), 'utf8'), /\{\{PROJECT_NAME\}\}/, `${file} still has the placeholder`);
        }
        assert.match(readFileSync(path.join(project, 'README.md'), 'utf8'), /fixture-app/);

        for (const name of ['ui_components', 'page-generator', 'custom_components']) {
            assert.equal(lstatSync(path.join(project, 'lib', name)).isSymbolicLink(), true, `lib/${name} must be a link`);
        }
        assert.equal(existsSync(path.join(project, 'lib', 'ui_components', 'theme.css')), true);
    } finally { cleanup(temp, project); }
});

test('generator refuses a destination that already has content and leaves it untouched', () => {
    const temp = mkdtempSync(path.join(os.tmpdir(), 'b4a-publish-create-'));
    const project = path.join(temp, 'fixture-app');
    mkdirSync(project);
    writeFileSync(path.join(project, 'keep.txt'), 'existing work\n');
    try {
        const result = create(project);
        assert.equal(result.status, 1, result.stderr + result.stdout);
        assert.match(result.stderr, /目的地已存在且非空/);
        assert.deepEqual(readdirSync(project), ['keep.txt']);
        assert.equal(readFileSync(path.join(project, 'keep.txt'), 'utf8'), 'existing work\n');
    } finally { cleanup(temp, project); }
});
