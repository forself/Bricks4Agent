#!/usr/bin/env node
'use strict';

// Host-run broker + ContainerManager end-to-end: the broker runs on this machine with
// FunctionPool:ContainerManager enabled and drives the docker/podman CLI to spawn a real agent
// container through POST /api/v1/agents/spawn. Checks:
//   - the run arguments' §13.2 hardening is in effect (read-only rootfs, noexec /tmp tmpfs,
//     cap-drop ALL, no-new-privileges, pids and memory limits, no mounts, dedicated network);
//   - the agent registers with the registration credential the broker issued for the spawn (handed over
//     as a secret environment variable: present in the container, absent from its arguments and from
//     the broker's responses and logs), loads the baked-in manual and completes one run, whose only
//     stdout line is the fixed governed reply {"type":"final","code":"completed"};
//   - spawn input is constrained (broker_url, max_iterations, /workers/spawn refusals);
//   - /agents/stop removes the container (rm -f -v) and revokes the agent's registration credential;
//   - a second spawn of an agent whose container still exists fails without revoking that container's
//     credential;
//   - after a broker restart (same database and keys), a second spawned agent container that is started
//     again registers a new session with the credential issued at spawn and completes another run.
// CONTAINER_ENGINE=docker uses docker; the default is podman. Needs the agent image
// (built here unless SKIP_IMAGE_BUILD is set).

const assert = require('assert');
const crypto = require('crypto');
const fs = require('fs');
const http = require('http');
const net = require('net');
const os = require('os');
const path = require('path');
const { spawn } = require('child_process');

const { BrokerClient } = require('../lib/broker-client');
const {
    FINAL_COMPLETED,
    ROOT,
    assertContainerHardened,
    buildImages,
    containerEngine,
    governedResponseLines,
    run,
} = require('./lib/container-stack');

const engine = containerEngine();
const hostAlias = engine === 'docker' ? 'host.docker.internal' : 'host.containers.internal';
const ADMIN_PRINCIPAL_ID = 'prn_spawn_admin';
const ADMIN_TASK_ID = 'task_spawn_admin';
const ADMIN_REGISTRATION_SECRET = crypto.randomBytes(32).toString('base64url');
const realModel = process.env.SPAWN_OLLAMA_MODEL?.trim();
const TEST_MODEL = realModel || 'spawn-test-model';
const scaffoldEval = process.env.SPAWN_SCAFFOLD_EVAL === '1';
const cloudEval = scaffoldEval && process.env.SPAWN_EVAL_PROVIDER === 'anthropic';
const evalModel = cloudEval ? 'claude-sonnet-5-5' : TEST_MODEL;
const evalApiKey = process.env.SPAWN_EVAL_ANTHROPIC_KEY;
delete process.env.SPAWN_EVAL_ANTHROPIC_KEY;
const scaffoldRequest = '/建立 完整系統雛形：設備借用管理。用繁體中文，以自訂元件庫製作同一資源的列表、明細及新增／編輯表單共三頁。三頁資料一致：設備名稱、借用人、歸還日期、狀態（待借出、借出中、已歸還）。列表可新增並進入明細，明細可編輯，表單可儲存。不要登入頁、外部資源或其他頁。 #EquipmentLoans';
// The work item of every spawn here: the fake model below ends the run at once with the fixed governed reply.
const SMOKE_RUN = 'This is a spawn smoke test. Do not call a tool. Finish the run.';

function sleep(ms) {
    return new Promise((resolve) => setTimeout(resolve, ms));
}

async function getFreePort(address = '127.0.0.1') {
    return await new Promise((resolve, reject) => {
        const server = net.createServer();
        server.on('error', reject);
        server.listen(0, address, () => {
            const { port } = server.address();
            server.close(() => resolve(port));
        });
    });
}

async function getAgentIngressUrl() {
    if (engine !== 'podman' || process.platform !== 'win32') return '';
    const machine = await run(engine, ['machine', 'list', '--format', '{{.VMType}} {{.Default}}']);
    if (!machine.stdout.split(/\r?\n/).includes('wsl true')) return '';
    const mode = await run(engine, ['machine', 'inspect', '--format', '{{.UserModeNetworking}}']);
    if (mode.stdout.trim() !== 'false') return '';
    const routes = await run(engine, ['machine', 'ssh', 'ip -4 route show default']);
    const gateway = routes.stdout.match(/^default via ([\d.]+) /m)?.[1];
    assert(gateway && net.isIPv4(gateway), 'Could not find the Podman WSL gateway');
    return `http://${gateway}:${await getFreePort(gateway)}`;
}

async function startFakeOllama() {
    const port = await getFreePort();
    const bodies = [];
    const server = http.createServer((req, res) => {
        let body = '';
        req.on('data', (chunk) => { body += chunk; });
        req.on('end', () => {
            bodies.push(body);
            res.setHeader('Content-Type', 'application/json');
            if (req.method === 'GET' && req.url === '/api/tags') {
                res.end(JSON.stringify({ models: [{ name: TEST_MODEL, size: 1 }] }));
            } else if (req.method === 'POST' && req.url === '/api/chat') {
                const parsed = body ? JSON.parse(body) : {};
                res.end(JSON.stringify({
                    model: parsed.model || TEST_MODEL,
                    message: { content: FINAL_COMPLETED, tool_calls: [], thinking: '' },
                    total_duration: 1,
                    eval_count: 1,
                }));
            } else if (req.method === 'GET' && req.url === '/') {
                res.end('"ok"');
            } else {
                res.statusCode = 404;
                res.end('{}');
            }
        });
    });
    await new Promise((resolve, reject) => {
        server.on('error', reject);
        server.listen(port, '127.0.0.1', resolve);
    });
    return { port, seen: () => bodies.join(' '), close: () => new Promise((resolve) => server.close(resolve)) };
}

async function buildBroker() {
    if (process.env.SKIP_BROKER_BUILD) return;
    const result = await run('dotnet', ['build', '--nologo', '-v', 'q', '-m:1', '/nodeReuse:false', 'packages/csharp/broker/Broker.csproj']);
    assert.strictEqual(result.code, 0, `Broker build failed.\n${result.stdout}\n${result.stderr}`);
}

// A restart reuses the same options (port, database, keys): only the process is new.
async function startBroker({ brokerPort, poolPort, upstreamPort, agentBrokerUrl, agentIngressUrl, privateKeyBase64, scopedTokenSecret, masterKeyBase64, runtime, networkName, tempDir, overrides = {} }) {
    const logs = { stdout: '', stderr: '' };
    const child = spawn('dotnet', ['run', '--no-build', '--no-launch-profile', '--project', 'packages/csharp/broker/Broker.csproj'], {
        cwd: ROOT,
        env: {
            ...process.env,
            ASPNETCORE_URLS: `http://127.0.0.1:${brokerPort}`,
            AgentIngress__Url: agentIngressUrl,
            Database__Path: path.join(tempDir, 'broker.db'),
            HighLevelCoordinator__AccessRoot: path.join(tempDir, 'workspaces'),
            Broker__ScopedToken__Secret: scopedTokenSecret,
            Broker__Encryption__MasterKeyBase64: masterKeyBase64,
            Broker__Encryption__EcdhPrivateKeyBase64: privateKeyBase64,
            Embedding__Enabled: 'false',
            RagSeed__Enabled: 'false',
            LineChatGateway__RagEnabled: 'false',
            LlmProxy__Enabled: 'true',
            LlmProxy__Provider: 'ollama',
            LlmProxy__BaseUrl: `http://127.0.0.1:${upstreamPort}`,
            LlmProxy__DefaultModel: TEST_MODEL,
            LlmProxy__AllowModelOverride: 'false',
            LlmProxy__SupportsToolCalling: 'true',
            LlmProxy__StreamingEnabled: 'false',
            HighLevelLlm__BaseUrl: `http://127.0.0.1:${upstreamPort}`,
            HighLevelLlm__DefaultModel: TEST_MODEL,
            DevelopmentSeed__Enabled: 'true',
            DevelopmentSeed__PrincipalId: ADMIN_PRINCIPAL_ID,
            DevelopmentSeed__DisplayName: 'Spawn Test Admin',
            DevelopmentSeed__TaskId: ADMIN_TASK_ID,
            DevelopmentSeed__TaskType: 'analysis',
            DevelopmentSeed__AssignedRoleId: 'role_admin',
            DevelopmentSeed__RegistrationSecret: ADMIN_REGISTRATION_SECRET,
            FunctionPool__Enabled: 'true',
            FunctionPool__ListenPort: String(poolPort),
            FunctionPool__BindAddress: '127.0.0.1',
            FunctionPool__StrictMode: 'false',
            FunctionPool__ContainerManager__Enabled: 'true',
            FunctionPool__ContainerManager__Runtime: runtime,
            FunctionPool__ContainerManager__NetworkName: '',
            FunctionPool__ContainerManager__AgentBrokerUrl: agentBrokerUrl,
            FunctionPool__ContainerManager__WorkerImages__agent__Image: 'bricks4agent-agent:latest',
            FunctionPool__ContainerManager__WorkerImages__agent__MemoryLimit: '512m',
            FunctionPool__ContainerManager__WorkerImages__agent__NetworkName: networkName,
            ...overrides,
        },
        stdio: ['ignore', 'pipe', 'pipe'],
    });
    child.stdout.on('data', (chunk) => { logs.stdout += chunk.toString(); });
    child.stderr.on('data', (chunk) => { logs.stderr += chunk.toString(); });

    const startedAt = Date.now();
    while (Date.now() - startedAt < 90000) {
        try {
            const response = await fetch(`http://127.0.0.1:${brokerPort}/api/v1/health`);
            if (response.ok) {
                return {
                    logs,
                    async stop() {
                        if (!child.killed) child.kill();
                        await Promise.race([new Promise((resolve) => child.once('exit', resolve)), sleep(5000)]);
                    },
                };
            }
        } catch (_) {
            // keep polling
        }
        if (child.exitCode !== null) break;
        await sleep(500);
    }
    child.kill();
    throw new Error(`Broker did not become healthy.\n${logs.stdout}\n${logs.stderr}`);
}

// The broker drives the runtime CLI through this wrapper, which records each invocation's arguments
// (one line per call) and then runs the real CLI: the test can then check the CLI argv itself.
function writeArgvRecordingRuntime(tempDir) {
    const argvLog = path.join(tempDir, 'runtime-argv.log');
    if (process.platform === 'win32') {
        const wrapper = path.join(tempDir, 'runtime-argv.cmd');
        fs.writeFileSync(wrapper, [
            '@echo off',
            `echo %*>>"${argvLog}"`,
            `${engine} %*`,
            'exit /b %ERRORLEVEL%',
            '',
        ].join('\r\n'));
        return { wrapper, argvLog };
    }
    const wrapper = path.join(tempDir, 'runtime-argv.sh');
    fs.writeFileSync(wrapper, [
        '#!/bin/sh',
        `printf '%s\\n' "$*" >> '${argvLog}'`,
        `exec ${engine} "$@"`,
        '',
    ].join('\n'), { mode: 0o700 });
    return { wrapper, argvLog };
}

function readArgvLog(argvLog) {
    try {
        return fs.readFileSync(argvLog, 'utf8');
    } catch (_) {
        return '';
    }
}

async function waitForBrokerDown(brokerPort, timeoutMs) {
    const startedAt = Date.now();
    while (Date.now() - startedAt < timeoutMs) {
        try {
            await fetch(`http://127.0.0.1:${brokerPort}/api/v1/health`);
        } catch (_) {
            return; // connection refused: the old process is gone
        }
        await sleep(500);
    }
    throw new Error(`Broker on port ${brokerPort} is still answering ${timeoutMs} ms after it was stopped`);
}

async function adminPost(client, route, body) {
    return await client._encryptedPost(route, { scoped_token: client.scopedToken, ...body });
}

async function waitForExit(containerId, timeoutMs) {
    const startedAt = Date.now();
    while (Date.now() - startedAt < timeoutMs) {
        const state = await run(engine, ['inspect', '--format', '{{.State.Status}}', containerId]);
        if (state.code === 0 && state.stdout.trim() === 'exited') return;
        await sleep(1000);
    }
    throw new Error(`Agent container ${containerId} did not exit within ${timeoutMs} ms`);
}

function countOccurrences(text, needle) {
    return text.split(needle).length - 1;
}

// Count provider-reported usage without retaining the request or response contents.
async function startAnthropicMeter() {
    const apiKey = evalApiKey;
    assert(apiKey, 'Set SPAWN_EVAL_ANTHROPIC_KEY for the isolated Anthropic evaluation');
    const localKey = crypto.randomBytes(32).toString('hex');
    const usage = { requests: 0, input: 0, output: 0, cacheRead: 0, cacheWrite: 0 };
    const server = http.createServer(async (req, res) => {
        if (req.headers['x-api-key'] !== localKey) return res.writeHead(403).end();
        const message = req.method === 'POST' && req.url === '/v1/messages';
        const models = req.method === 'GET' && req.url === '/v1/models';
        if (!message && !models) return res.writeHead(404).end();
        try {
            let body;
            if (message) {
                if (usage.requests >= 12) return res.writeHead(429).end();
                const chunks = [];
                for await (const chunk of req) chunks.push(chunk);
                body = Buffer.concat(chunks);
                const parsed = JSON.parse(body);
                if (parsed.model !== evalModel || parsed.max_tokens > 4096 || parsed.stream) return res.writeHead(400).end();
                usage.requests++;
            }
            const upstream = await fetch(`https://api.anthropic.com${req.url}`, {
                method: req.method, body,
                headers: { 'x-api-key': apiKey, 'anthropic-version': '2023-06-01', 'content-type': 'application/json' },
                signal: AbortSignal.timeout(115000),
            });
            const json = await upstream.json();
            if (message && json.usage) {
                usage.input += json.usage.input_tokens ?? 0;
                usage.output += json.usage.output_tokens ?? 0;
                usage.cacheRead += json.usage.cache_read_input_tokens ?? 0;
                usage.cacheWrite += json.usage.cache_creation_input_tokens ?? 0;
            }
            res.writeHead(upstream.status, { 'content-type': 'application/json' }).end(JSON.stringify(json));
        } catch {
            res.writeHead(502).end('Model request failed');
        }
    });
    await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', resolve);
    });
    return { localKey, url: `http://127.0.0.1:${server.address().port}`, usage, close: () => new Promise(resolve => server.close(resolve)) };
}

// Exercise LINE's signed Broker route, the real container, and the real worker.
// No production DB, LINE access token, Drive credentials or user account are used.
async function testLineGeneration(options) {
    assert(realModel || cloudEval, 'Set SPAWN_OLLAMA_MODEL to a real Ollama model');
    const root = options.tempDir;
    const userId = 'game-smoke';
    const lineSecret = crypto.randomBytes(32).toString('base64url');
    const workerSecret = crypto.randomBytes(32).toString('base64url');
    const outputRoot = path.join(root, 'generation');
    fs.mkdirSync(outputRoot);
    const broker = await startBroker({
        ...options,
        overrides: {
            ...(options.meter && {
                LlmProxy__Provider: 'anthropic',
                LlmProxy__ApiFormat: 'messages',
                LlmProxy__DefaultModel: evalModel,
                LlmProxy__BaseUrl: options.meter.url,
                LlmProxy__ApiKey: options.meter.localKey,
                LlmProxy__MaxOutputTokens: '4096',
            }),
            HighLevelCoordinator__Generation__SystemScaffoldMode: 'Governed',
            HighLevelExecutionModelPolicy__Enabled: 'false',
            HighLevelLlm__Enabled: 'false',
            LineChatGateway__Enabled: 'false',
            GoogleDriveDelivery__Enabled: 'false',
            Generation__OutputRoot: outputRoot,
            WorkerAuth__Enforce: 'true',
            WorkerAuth__Credentials__0__WorkerType: 'line-worker',
            WorkerAuth__Credentials__0__KeyId: 'line-test',
            WorkerAuth__Credentials__0__SharedSecret: lineSecret,
            WorkerAuth__Credentials__0__Status: 'active',
            WorkerAuth__Credentials__1__WorkerType: 'generation-worker',
            WorkerAuth__Credentials__1__KeyId: 'generation-test',
            WorkerAuth__Credentials__1__SharedSecret: workerSecret,
            WorkerAuth__Credentials__1__Status: 'active',
            WorkerAuth__Credentials__2__Status: 'inactive',
        },
    });
    const worker = spawn('dotnet', ['run', '--no-launch-profile', '--project', 'packages/csharp/workers/generation-worker/GenerationWorker.csproj'], {
        cwd: ROOT,
        env: {
            ...process.env,
            WORKER_Generation__ToolsRoot: ROOT,
            WORKER_Generation__OutputRoot: outputRoot,
            WORKER_Worker__BrokerHost: '127.0.0.1',
            WORKER_Worker__BrokerPort: String(options.poolPort),
            WORKER_Worker__Auth__WorkerType: 'generation-worker',
            WORKER_Worker__Auth__KeyId: 'generation-test',
            WORKER_Worker__Auth__SharedSecret: workerSecret,
        },
        stdio: ['ignore', 'pipe', 'pipe'],
    });
    let logs = '';
    worker.stdout.on('data', chunk => { logs += chunk; });
    worker.stderr.on('data', chunk => { logs += chunk; });
    const base = `http://127.0.0.1:${options.brokerPort}`;
    async function post(route, body, headers = {}) {
        const response = await fetch(base + route, {
            method: 'POST', body, headers: { 'Content-Type': 'application/json', ...headers },
            signal: AbortSignal.timeout(30000),
        });
        const json = await response.json();
        assert(response.ok && json.success, `${route}: ${response.status} ${json.message}`);
        return { data: json.data, cookie: response.headers.get('set-cookie')?.split(';')[0] };
    }
    async function line(message) {
        const route = '/api/v1/high-level/line/process';
        const body = JSON.stringify({ user_id: userId, message });
        const timestamp = new Date().toISOString().replace(/Z$/, '0000+00:00');
        const nonce = crypto.randomUUID().replaceAll('-', '');
        const hash = crypto.createHash('sha256').update(body).digest('hex');
        const signature = crypto.createHmac('sha256', lineSecret)
            .update(['POST', route, hash, 'line-worker', 'line-test', timestamp, nonce].join('\n')).digest('base64');
        return (await post(route, body, {
            'X-B4A-Worker-Type': 'line-worker', 'X-B4A-Key-Id': 'line-test',
            'X-B4A-Timestamp': timestamp, 'X-B4A-Nonce': nonce, 'X-B4A-Signature': signature,
        })).data;
    }
    try {
        for (let waited = 0; !logs.includes('connected and registered'); waited += 500) {
            assert(waited < 90000 && worker.exitCode === null, `Generation worker did not register:\n${logs}`);
            await sleep(500);
        }
        await line('hello');
        const { cookie } = await post('/api/v1/local-admin/login', JSON.stringify({
            password: 'admin', new_password: crypto.randomBytes(24).toString('base64url'),
        }));
        assert(cookie, 'Isolated admin login did not set a cookie');
        await post('/api/v1/local-admin/line/users/registration/review', JSON.stringify({ user_id: userId, action: 'member' }), { Cookie: cookie });
        await post('/api/v1/local-admin/line/users/permissions', JSON.stringify({ user_id: userId, allow_production: true }), { Cookie: cookie });
        const draft = await line(scaffoldEval ? scaffoldRequest : '/create \u91cd\u65b0\u751f\u6210\u4e95\u5b57\u904a\u6232\u7db2\u9801\uff0c\u512a\u5148\u4f7f\u7528\u81ea\u8a02\u5143\u4ef6\u5eab #game1');
        assert(!draft.error && draft.draft, `LINE did not accept the generation draft: ${draft.reply}`);
        const startedAt = Date.now();
        const confirmed = await line('y');
        const taskId = confirmed.created_task?.taskId ?? confirmed.created_task?.task_id;
        assert(!confirmed.error && taskId && !confirmed.atomic_chain_id,
            `LINE did not start governed generation: ${confirmed.reply}\n${broker.logs.stdout.slice(-4500)}`);
        assert(/^[a-zA-Z0-9_-]+$/.test(taskId));
        const { DatabaseSync } = require('node:sqlite');
        const db = new DatabaseSync(path.join(root, 'broker.db'), { readOnly: true });
        try {
            const doc = db.prepare('SELECT content_ref FROM shared_context_entries WHERE document_id = ? ORDER BY version DESC LIMIT 1');
            let state;
            for (let waited = 0; waited < (scaffoldEval ? 420000 : 180000); waited += 500) {
                const row = doc.get(`generation.run.${taskId}`);
                state = row ? JSON.parse(row.content_ref) : null;
                const status = String(state?.status ?? state?.Status).toLowerCase();
                if (status === 'delivered' || status === 'failed') break;
                await sleep(500);
            }
            if (scaffoldEval) {
                const rows = db.prepare('SELECT capability_id AS capability, execution_state AS state, result_payload AS result FROM execution_requests WHERE task_id = ? ORDER BY created_at').all(taskId);
                const usage = options.meter?.usage;
                console.log(JSON.stringify({
                    model: evalModel, taskId, status: state?.Status, reason: state?.FailureReason,
                    elapsedSec: (Date.now() - startedAt) / 1000, pageCount: state?.PageCount,
                    modelCalls: usage?.requests ?? (broker.logs.stdout.match(/Start processing HTTP request POST .*\/api\/chat\b/g) || []).length,
                    calls: rows.map(({ capability, state, result }) => {
                        try {
                            const parsed = JSON.parse(result);
                            return { capability, state, ok: parsed?.ok ?? null, errors: parsed?.errors?.map(item => item.code) };
                        } catch { return { capability, state }; }
                    }),
                    usage, estimatedUsd: usage && (2 * usage.input + 10 * usage.output + .2 * usage.cacheRead + 2.5 * usage.cacheWrite) / 1e6,
                }));
            }
            assert.equal(String(state?.status ?? state?.Status).toLowerCase(), 'delivered',
                `Generation did not deliver. State: ${state?.status ?? state?.Status} (${state?.FailureReason ?? ''})\n${logs}\n${broker.logs.stdout.slice(-5000)}`);
            assert(state.ContainerId && state.RequestId && state.EvidenceDocumentId, 'Missing container or Broker execution evidence');
            const delivered = state.delivered_file_path ?? state.deliveredFilePath ?? state.DeliveredFilePath;
            assert(delivered && fs.existsSync(delivered), 'Broker did not store the delivered ZIP');
            assert.equal(crypto.createHash('sha256').update(fs.readFileSync(delivered)).digest('hex'), state.ZipSha256);
            const output = scaffoldEval ? process.env.SPAWN_EVAL_OUTPUT : process.env.SPAWN_GAME_OUTPUT;
            if (output) {
                fs.copyFileSync(delivered, output, fs.constants.COPYFILE_EXCL);
            }
            console.log(`[${scaffoldEval ? 'scaffold-eval' : 'game1'}] ${taskId} / ${state.RequestId}: ${evalModel} via container ${state.ContainerId.slice(0, 12)}; ZIP delivered by the isolated Broker.`);
        } finally {
            db.close();
        }
    } finally {
        worker.kill();
        await Promise.race([new Promise(resolve => worker.once('exit', resolve)), sleep(5000)]);
        await broker.stop();
        const remaining = await run(engine, ['ps', '-aq', '--filter', `network=${options.networkName}`]);
        for (const id of remaining.stdout.split(/\s+/).filter(value => /^[0-9a-f]{12,64}$/.test(value))) {
            await run(engine, ['rm', '-f', '-v', id]);
        }
    }
}

async function main() {
    const id = crypto.randomBytes(3).toString('hex');
    const networkName = `b4a-spawn-test-${id}`;
    const agentId = `s${id}`;
    const restartAgentId = `r${id}`;
    const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'b4a-spawn-test-'));
    const { privateKey, publicKey } = crypto.generateKeyPairSync('ec', {
        namedCurve: 'P-256',
        privateKeyEncoding: { type: 'pkcs8', format: 'der' },
        publicKeyEncoding: { type: 'spki', format: 'der' },
    });
    const publicKeyBase64 = Buffer.from(publicKey).toString('base64');

    let upstream = null;
    let meter = null;
    let broker = null;
    let containerId = null;
    let restartContainerId = null;

    try {
        if (!process.env.SKIP_IMAGE_BUILD) {
            await buildImages(engine, [['bricks4agent-agent:latest', 'tools/agent/Containerfile']], process.env);
        }
        await buildBroker();

        const network = await run(engine, ['network', 'create', networkName]);
        assert.strictEqual(network.code, 0, `network create failed: ${network.stderr}`);

        const runtimeCli = writeArgvRecordingRuntime(tempDir);
        if (cloudEval) meter = await startAnthropicMeter();
        else if (!realModel) upstream = await startFakeOllama();
        const brokerPort = await getFreePort();
        const agentIngressUrl = await getAgentIngressUrl();
        const agentBrokerUrl = agentIngressUrl || `http://${hostAlias}:${brokerPort}`;
        const brokerOptions = {
            brokerPort,
            poolPort: await getFreePort(),
            upstreamPort: upstream?.port ?? 11434,
            agentBrokerUrl,
            agentIngressUrl,
            privateKeyBase64: Buffer.from(privateKey).toString('base64'),
            scopedTokenSecret: crypto.randomBytes(48).toString('base64'),
            masterKeyBase64: crypto.randomBytes(32).toString('base64'),
            runtime: scaffoldEval ? engine : runtimeCli.wrapper,
            networkName,
            tempDir,
        };
        if (scaffoldEval || process.env.SPAWN_LINE_GAME === '1') {
            await testLineGeneration({ ...brokerOptions, meter });
            return;
        }
        broker = await startBroker(brokerOptions);

        if (agentIngressUrl) {
            for (const route of ['/line-admin.html', '/api/v1/local-admin/status', '/api/v1/portal/me']) {
                const response = await fetch(agentIngressUrl + route);
                assert.strictEqual(response.status, 404, `agent ingress must not expose ${route}`);
            }
            const response = await fetch(agentIngressUrl + '/api/v1/agents/spawn', { method: 'POST' });
            assert.strictEqual(response.status, 404, 'agent ingress must not expose administrative POST routes');
        }

        let admin = new BrokerClient(`http://127.0.0.1:${brokerPort}`, publicKeyBase64);
        await admin.registerSession(ADMIN_PRINCIPAL_ID, ADMIN_TASK_ID, 'role_admin', ADMIN_REGISTRATION_SECRET);

        // /workers/spawn: agents and caller-supplied environments are refused.
        await assert.rejects(() => adminPost(admin, '/api/v1/workers/spawn', { worker_type: 'agent' }), /Broker error 400/);
        await assert.rejects(() => adminPost(admin, '/api/v1/workers/spawn', {
            worker_type: 'file-worker', environment: { NODE_OPTIONS: '--require /tmp/x.js' },
        }), /Broker error 400/);

        const created = await adminPost(admin, '/api/v1/agents/create', {
            agent_id: agentId,
            display_name: 'Spawn hardening test',
            task_type: 'analysis',
        });
        assert.strictEqual(created.success, true, `agents/create failed: ${JSON.stringify(created)}`);
        const canonicalAgentId = created.data.agent_id;

        // broker_url may only repeat the configured AgentBrokerUrl.
        await assert.rejects(() => adminPost(admin, '/api/v1/agents/spawn', {
            agent_id: canonicalAgentId, broker_url: 'http://elsewhere.invalid:5000',
        }), /Broker error 400/);

        const spawned = await adminPost(admin, '/api/v1/agents/spawn', {
            agent_id: canonicalAgentId,
            run: SMOKE_RUN,
            max_iterations: 100000,
        });
        assert.strictEqual(spawned.success, true, `agents/spawn failed: ${JSON.stringify(spawned)}\n${broker.logs.stdout.slice(-4000)}`);
        containerId = spawned.data.container_id;
        assert(containerId, 'agents/spawn returned no container id');
        assert(spawned.data.registration_credential_id, 'agents/spawn reports the id of the credential it issued');
        assert(!('registration_secret' in spawned.data), 'agents/spawn must not return the secret');

        await waitForExit(containerId, 180000);

        const inspected = await run(engine, ['inspect', containerId]);
        assert.strictEqual(inspected.code, 0, `inspect failed: ${inspected.stderr}`);
        const [container] = JSON.parse(inspected.stdout);
        const host = container.HostConfig || {};
        const env = (container.Config && container.Config.Env) || [];
        const tmpfs = (host.Tmpfs && host.Tmpfs['/tmp']) || '';
        const logs = await run(engine, ['logs', containerId]);
        const output = `${logs.stdout}\n${logs.stderr}`;

        assert.strictEqual(container.State.ExitCode, 0, `agent exited with ${container.State.ExitCode}\n${output}`);
        assert.strictEqual(host.ReadonlyRootfs, true, 'ReadonlyRootfs');
        assert((host.SecurityOpt || []).some((opt) => /^no-new-privileges(:true)?$/.test(opt)), `SecurityOpt ${JSON.stringify(host.SecurityOpt)}`);
        assert.strictEqual(Number(host.PidsLimit), 256, 'PidsLimit');
        assert.strictEqual(Number(host.Memory), 512 * 1024 * 1024, 'Memory');
        for (const option of ['noexec', 'nosuid', 'nodev', 'size=64m']) {
            assert(tmpfs.includes(option), `/tmp tmpfs options ${JSON.stringify(tmpfs)} lack ${option}`);
        }
        assert.strictEqual((container.Mounts || []).filter((m) => m.Type === 'bind' || m.Type === 'volume').length, 0,
            `agent must have no mounts: ${JSON.stringify(container.Mounts)}`);
        assert.deepStrictEqual(Object.keys(container.NetworkSettings?.Networks ?? {}), [networkName],
            'agent runs only on its dedicated network');
        assert.notStrictEqual(host.Privileged, true, 'Privileged');
        assert(/^10001(:|$)/.test(String(container.Config.User || '')), `User ${container.Config.User}`);
        assert(env.includes(`BROKER_URL=${agentBrokerUrl}`), 'BROKER_URL is the configured AgentBrokerUrl');
        assert(env.includes('AGENT_MAX_ITERATIONS=50'), 'max_iterations is capped');

        // The registration secret reached the container through the CLI environment (-e NAME); the runtime's
        // inspect output shows it, but it is not in the container's arguments, the spawn response or any log.
        const secretEntry = env.find((entry) => entry.startsWith('BROKER_REGISTRATION_SECRET='));
        assert(secretEntry, 'the agent container has BROKER_REGISTRATION_SECRET');
        const agentSecret = secretEntry.slice('BROKER_REGISTRATION_SECRET='.length);
        assert(agentSecret.length >= 32, 'the issued registration secret is long enough');
        assert(agentSecret !== ADMIN_REGISTRATION_SECRET, 'the agent gets its own credential');
        const containerArgs = [container.Path, ...(container.Args || []), ...((container.Config && container.Config.Cmd) || []), ...((container.Config && container.Config.Entrypoint) || [])];
        assert(!containerArgs.some((arg) => String(arg).includes(agentSecret)), 'the secret is not in the container arguments');
        assert(!JSON.stringify(spawned).includes(agentSecret), 'the secret is not in the spawn response');
        assert(!output.includes(agentSecret), 'the agent does not log the secret');
        assert(!broker.logs.stdout.includes(agentSecret) && !broker.logs.stderr.includes(agentSecret), 'the broker does not log the secret');
        if (upstream) assert(!upstream.seen().includes(agentSecret), 'the model provider never receives the secret');

        // The runtime CLI's own argv: the run command names the secret variable but never carries its value.
        const runLines = readArgvLog(runtimeCli.argvLog).split(/\r?\n/).filter((line) => /^run\s/.test(line.trim()));
        assert.strictEqual(runLines.length, 1, `one recorded "${engine} run" call expected, got ${runLines.length}`);
        const runArgv = runLines[0].trim().split(/\s+/);
        assert(!runLines[0].includes(agentSecret), 'the secret is not in the runtime CLI arguments');
        assert(runArgv.some((arg, index) => arg === '-e' && runArgv[index + 1] === 'BROKER_REGISTRATION_SECRET'),
            `the run command passes the secret by name only (-e BROKER_REGISTRATION_SECRET)\n${runLines[0]}`);
        assert(!runArgv.some((arg) => /^"?BROKER_REGISTRATION_SECRET=/.test(arg)), 'no NAME=value form for the secret');
        const imageIndex = runArgv.indexOf('bricks4agent-agent:latest');
        for (const flag of ['--read-only', '--tmpfs', '--cap-drop', '--security-opt', '--pids-limit', '--memory', '--network']) {
            const flagIndex = runArgv.indexOf(flag);
            assert(flagIndex > 0 && flagIndex < imageIndex, `${flag} is passed before the image\n${runLines[0]}`);
        }
        assert.strictEqual(runArgv[runArgv.indexOf('--cap-drop') + 1], 'ALL');
        assertContainerHardened('spawned agent', container, {
            noMounts: true,
            capDropAllArgVerified: engine === 'podman',
        });
        assert(!runArgv.includes('-v') && !runArgv.includes('-p'), `no volume or port flags for an agent\n${runLines[0]}`);
        console.log(`[spawn] recorded ${engine} CLI call: ${runLines[0].trim()}`);

        assert(output.includes('Loading project manual: /app/AGENT.md'), `agent should load the baked-in manual\n${output}`);
        assert.deepStrictEqual(governedResponseLines(output), [FINAL_COMPLETED],
            `agent should complete one run and print only the fixed governed reply\n${output}`);
        assert(output.includes('[Governed] session closed'), `agent should close its session\n${output}`);
        console.log(`[spawn] ${engine} agent container ${containerId}: hardened, registered and completed a run.`);

        // /agents/stop removes the container (rm -f -v).
        const stopped = await adminPost(admin, '/api/v1/agents/stop', { agent_id: canonicalAgentId });
        assert.strictEqual(stopped.success, true, `agents/stop failed: ${JSON.stringify(stopped)}`);
        const gone = await run(engine, ['inspect', containerId]);
        assert.notStrictEqual(gone.code, 0, 'agents/stop should remove the container');
        containerId = null;

        // Stopping the agent revoked its credential: the same secret can no longer register.
        const stoppedAgent = new BrokerClient(`http://127.0.0.1:${brokerPort}`, publicKeyBase64);
        await assert.rejects(
            () => stoppedAgent.registerSession(created.data.principal_id, created.data.task_id, created.data.role_id, agentSecret),
            (error) => error.status === 401 && error.brokerMessage === 'Registration rejected.'
        );

        // ── Broker restart: a spawned agent registers again with the credential issued at spawn ──
        const createdRestart = await adminPost(admin, '/api/v1/agents/create', {
            agent_id: restartAgentId,
            display_name: 'Spawn restart test',
            task_type: 'analysis',
        });
        assert.strictEqual(createdRestart.success, true, `agents/create failed: ${JSON.stringify(createdRestart)}`);
        const restartCanonicalId = createdRestart.data.agent_id;
        const spawnedRestart = await adminPost(admin, '/api/v1/agents/spawn', {
            agent_id: restartCanonicalId,
            run: SMOKE_RUN,
        });
        assert.strictEqual(spawnedRestart.success, true, `agents/spawn failed: ${JSON.stringify(spawnedRestart)}`);
        restartContainerId = spawnedRestart.data.container_id;
        await waitForExit(restartContainerId, 180000);

        const firstInspect = JSON.parse((await run(engine, ['inspect', restartContainerId])).stdout)[0];
        const firstLogs = await run(engine, ['logs', restartContainerId]);
        const firstOutput = `${firstLogs.stdout}\n${firstLogs.stderr}`;
        assert.strictEqual(firstInspect.State.ExitCode, 0, `restart agent (before the broker restart) exited with ${firstInspect.State.ExitCode}\n${firstOutput}`);
        assert.strictEqual(countOccurrences(firstOutput, '[Governed] session closed'), 1, `one completed run before the restart\n${firstOutput}`);
        assert.deepStrictEqual(governedResponseLines(firstOutput), [FINAL_COMPLETED], `one governed reply before the restart\n${firstOutput}`);
        const restartSecretEntry = ((firstInspect.Config && firstInspect.Config.Env) || [])
            .find((entry) => entry.startsWith('BROKER_REGISTRATION_SECRET='));
        assert(restartSecretEntry, 'the restart agent container has BROKER_REGISTRATION_SECRET');
        const restartSecret = restartSecretEntry.slice('BROKER_REGISTRATION_SECRET='.length);

        // Spawning the same agent again while its container still exists fails (fixed container name). The broker
        // revokes only the credential it issued for the failed spawn: the existing container's credential stays
        // valid, so that container registers again after the broker restart below.
        await assert.rejects(() => adminPost(admin, '/api/v1/agents/spawn', {
            agent_id: restartCanonicalId,
            run: SMOKE_RUN,
        }), /Broker error 500/);
        const afterFailedSpawn = await adminPost(admin, '/api/v1/admin/registration-credentials/list', {
            principal_id: createdRestart.data.principal_id,
            task_id: createdRestart.data.task_id,
            include_inactive: true,
        });
        const restartCredentials = afterFailedSpawn.data.credentials;
        const keptCredential = restartCredentials.find((item) => item.credential_id === spawnedRestart.data.registration_credential_id);
        assert(keptCredential && !keptCredential.revoked_at, `a failed spawn must not revoke the running container's credential\n${JSON.stringify(restartCredentials)}`);
        assert.strictEqual(restartCredentials.length, 2, `two spawn credentials expected\n${JSON.stringify(restartCredentials)}`);
        const failedCredential = restartCredentials.find((item) => item.credential_id !== spawnedRestart.data.registration_credential_id);
        assert(failedCredential.revoked_at && failedCredential.revoke_reason === 'Spawn failed.', `the failed spawn's credential is revoked\n${JSON.stringify(failedCredential)}`);
        console.log('[spawn] a failed second spawn left the running container\'s credential valid.');

        await broker.stop();
        await waitForBrokerDown(brokerPort, 30000);
        broker = await startBroker(brokerOptions);

        // Start the same container again (what its restart policy does): same environment, same credential.
        const started = await run(engine, ['start', restartContainerId]);
        assert.strictEqual(started.code, 0, `${engine} start failed: ${started.stderr}`);
        await waitForExit(restartContainerId, 180000);

        const secondInspect = JSON.parse((await run(engine, ['inspect', restartContainerId])).stdout)[0];
        const secondLogs = await run(engine, ['logs', restartContainerId]);
        const secondOutput = `${secondLogs.stdout}\n${secondLogs.stderr}`;
        assert.strictEqual(secondInspect.State.ExitCode, 0, `restart agent (after the broker restart) exited with ${secondInspect.State.ExitCode}\n${secondOutput}`);
        const sessionIds = [...secondOutput.matchAll(/\[Governed\] session=(ses_[A-Za-z0-9_]+)/g)].map((match) => match[1]);
        assert.strictEqual(sessionIds.length, 2, `two registrations expected (before and after the restart)\n${secondOutput}`);
        assert.notStrictEqual(sessionIds[0], sessionIds[1], 'the agent registered a new session after the restart');
        assert.strictEqual(countOccurrences(secondOutput, '[Governed] session closed'), 2, `two completed runs expected\n${secondOutput}`);
        assert.deepStrictEqual(governedResponseLines(secondOutput), [FINAL_COMPLETED, FINAL_COMPLETED],
            `one governed reply per run expected\n${secondOutput}`);
        assert(!secondOutput.includes(restartSecret), 'the agent does not log the secret');
        assert(!broker.logs.stdout.includes(restartSecret) && !broker.logs.stderr.includes(restartSecret), 'the restarted broker does not log the secret');
        console.log(`[spawn] ${engine} agent container ${restartContainerId}: registered again after a broker restart (${sessionIds.join(' -> ')}).`);

        // The restarted broker still revokes the credential when the agent is stopped.
        admin = new BrokerClient(`http://127.0.0.1:${brokerPort}`, publicKeyBase64);
        await admin.registerSession(ADMIN_PRINCIPAL_ID, ADMIN_TASK_ID, 'role_admin', ADMIN_REGISTRATION_SECRET);
        const stoppedRestart = await adminPost(admin, '/api/v1/agents/stop', { agent_id: restartCanonicalId });
        assert.strictEqual(stoppedRestart.success, true, `agents/stop failed: ${JSON.stringify(stoppedRestart)}`);
        const revokedAgent = new BrokerClient(`http://127.0.0.1:${brokerPort}`, publicKeyBase64);
        await assert.rejects(
            () => revokedAgent.registerSession(createdRestart.data.principal_id, createdRestart.data.task_id, createdRestart.data.role_id, restartSecret),
            (error) => error.status === 401 && error.brokerMessage === 'Registration rejected.'
        );
        const stillThere = await run(engine, ['inspect', '--format', '{{.State.Status}}', restartContainerId]);
        if (stillThere.code === 0) {
            // The container list lives in the broker process; a restarted broker does not know this container.
            console.log(`[spawn] note: agents/stop after the restart left container ${restartContainerId} in place (${stillThere.stdout.trim()}); the test removes it.`);
        }

        console.log(`Container manager spawn test passed (${engine}).`);
    } finally {
        if (containerId) await run(engine, ['rm', '-f', '-v', containerId]);
        if (restartContainerId) await run(engine, ['rm', '-f', '-v', restartContainerId]);
        if (broker) await broker.stop();
        if (upstream) await upstream.close();
        if (meter) await meter.close();
        await run(engine, ['network', 'rm', networkName]);
        for (let attempt = 0; attempt < 20; attempt += 1) {
            try {
                fs.rmSync(tempDir, { recursive: true, force: true });
                break;
            } catch (_) {
                await sleep(250);
            }
        }
    }
}

main().catch((error) => {
    console.error(error);
    process.exit(1);
});
