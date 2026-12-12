// consumer-publish-smoke.mjs — 用目前的 Bricks4Agent 實際建一個 consumer 專案再發佈一次。
//
// 單元測試(test:publish-policy)用的是自製 fixture，不會複製真正的 ui_components、
// page-generator、custom_components，所以 lib 內真實檔案造成的發佈失敗(例如文件連結逃出
// lib，見 8911b90 與 4717e63)不會被抓到。這支腳本走 consumer 實際的路徑：
//   1. 複本模式：create-project --no-junction(釘 b4a.lock.json)→ git commit → publish.mjs
//   2. 連結模式：create-project(dev-link)→ publish.mjs
// 兩種模式都要發佈成功，產物要有 lib/SNAPSHOT.json，且 verify-sealed.mjs 再跑一次也要通過。
//
// 前提：B4A 工作區必須乾淨(釘版與連結模式發佈都會拒絕 DIRTY 的腳手架)。
// 產物：%TEMP%/b4a-consumer-smoke-*，結束時刪除(設 B4A_KEEP_SMOKE=1 保留以便除錯)。
// 用法：node tools/scripts/consumer-publish-smoke.mjs
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import process from 'node:process';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const node = process.execPath;
const createProject = path.join(repoRoot, 'tools', 'create-project', 'create-project.mjs');

function run(label, command, args, options = {}) {
    const result = spawnSync(command, args, { encoding: 'utf8', ...options });
    const output = `${result.stdout || ''}${result.stderr || ''}`.trim();
    if (result.status !== 0) {
        console.error(`✗ ${label}(結束碼 ${result.status})`);
        if (output) console.error(output.split('\n').map((line) => '    ' + line).join('\n'));
        throw new Error(label);
    }
    console.log(`✓ ${label}`);
    return output;
}

const dirty = spawnSync('git', ['-C', repoRoot, 'status', '--porcelain'], { encoding: 'utf8' });
if (dirty.status !== 0) {
    console.error('無法讀取 Bricks4Agent 的 git 狀態：' + (dirty.stderr || '').trim());
    process.exit(1);
}
if (dirty.stdout.trim()) {
    console.error('Bricks4Agent 工作區不乾淨，consumer 發佈會被釘版檢查拒絕。先 commit 或 stash：');
    console.error(dirty.stdout.trimEnd().split('\n').slice(0, 20).map((line) => '    ' + line).join('\n'));
    process.exit(1);
}

const temp = mkdtempSync(path.join(os.tmpdir(), 'b4a-consumer-smoke-'));
const gitIdentity = ['-c', 'user.name=b4a-consumer-smoke', '-c', 'user.email=b4a-consumer-smoke@localhost'];
let failed = false;

function publishAndVerify(project, mode) {
    run(`${mode}：publish.mjs`, node, [path.join(project, 'scripts', 'publish.mjs')], { cwd: project });
    const dist = path.join(project, 'dist');
    const snapshotPath = path.join(dist, 'lib', 'SNAPSHOT.json');
    if (!existsSync(snapshotPath)) {
        console.error(`✗ ${mode}：dist/lib/SNAPSHOT.json 不存在`);
        throw new Error('snapshot');
    }
    const snapshot = JSON.parse(readFileSync(snapshotPath, 'utf8'));
    const tree = snapshot?.bricks4agent?.tree || '(無 tree)';
    console.log(`✓ ${mode}：SNAPSHOT.json tree ${String(tree).slice(0, 12)}、dirty=${snapshot?.bricks4agent?.dirty}`);
    run(`${mode}：verify-sealed.mjs 獨立重跑`, node, [path.join(project, 'scripts', 'verify-sealed.mjs'), dist], { cwd: project });
}

try {
    // 1. 複本模式(釘版、可重現；團隊成員與 CI 的預設)
    const copyProject = path.join(temp, 'smoke-copy');
    run('複本模式：create-project --no-junction', node, [createProject, '--name', 'smoke-copy', '--dest', copyProject, '--no-junction'], { cwd: repoRoot });
    if (!existsSync(path.join(copyProject, 'b4a.lock.json'))) {
        console.error('✗ 複本模式：沒有產生 b4a.lock.json');
        throw new Error('lock');
    }
    run('複本模式：consumer git add', 'git', ['-C', copyProject, 'add', '-A']);
    run('複本模式：consumer git commit', 'git', ['-C', copyProject, ...gitIdentity, 'commit', '-q', '-m', 'consumer smoke']);
    publishAndVerify(copyProject, '複本模式');

    // 2. 連結模式(腳手架維護者在代理介面裡的日常用法)
    const linkProject = path.join(temp, 'smoke-link');
    run('連結模式：create-project(dev-link)', node, [createProject, '--name', 'smoke-link', '--dest', linkProject], { cwd: repoRoot });
    publishAndVerify(linkProject, '連結模式');
    console.log('\nconsumer 建專案與發佈 smoke 全部通過。');
} catch {
    failed = true;
    console.error('\nconsumer 發佈 smoke 失敗。');
} finally {
    if (process.env.B4A_KEEP_SMOKE === '1') console.log('保留產物：' + temp);
    else rmSync(temp, { recursive: true, force: true });
}
process.exit(failed ? 1 : 0);
