import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtemp, rm, writeFile, realpath } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { brokerEnv, catalogReference, checkContainer, defaultDigest, modelArgs, server, verifyModel } from '../container/isolated-llama.mjs';
import { validateAnswer } from '../container/isolated-catalog.js';

test('reference comes from the local component library, not the model or image', () => {
    const item = catalogReference('TextInput');
    assert.equal(item.category, 'form');
    assert.equal(item.kind, 'atomic');
    assert.match(item.catalog_sha256, /^[a-f0-9]{64}$/);
    assert.throws(() => catalogReference('UnknownB4ATestComponent'), /Unknown component/);
});

test('model binding verifies both the GGUF header and an independently pinned hash', async t => {
    const dir = await mkdtemp(path.join(tmpdir(), 'b4a-gguf-'));
    t.after(() => rm(dir, { recursive: true, force: true }));
    const file = path.join(dir, 'fixture.gguf');
    const digest = data => createHash('sha256').update(data).digest('hex');
    await writeFile(file, 'GGUFexample');
    assert.equal(await verifyModel(file, digest('GGUFexample')), await realpath(file));
    await assert.rejects(verifyModel(file, digest('GGUFchanged')), /digest/);
    await assert.rejects(verifyModel(dir, digest('GGUFexample')), /regular/);
    await assert.rejects(verifyModel('relative.gguf', digest('GGUFexample')), /absolute/);
    const invalid = Buffer.from([0xc7, 0x47, 0x55, 0x46]);
    await writeFile(file, invalid);
    await assert.rejects(verifyModel(file, digest(invalid)), /Not a GGUF/);
});

test('inference uses a fixed server and Unix socket, without publishing a port or enabling a tool', () => {
    assert.match(server, /^ghcr\.io\/ggml-org\/llama\.cpp@sha256:[0-9a-f]{64}$/);
    assert.equal(defaultDigest, 'daea797ee6a0390bb39e5326cc8655400d2adaff038a9ef663991723546af1f5');
    const args = modelArgs('/example.gguf', 'job-model', 48);
    assert.equal(args[args.indexOf('--reasoning') + 1], 'off');
    assert.equal(args[args.indexOf('--grammar') + 1], 'root ::= [A-Za-z] [A-Za-z0-9_]{0,63}');
    assert.deepEqual(JSON.parse(args[args.indexOf('--chat-template-kwargs') + 1]),
        { enable_thinking: false, reasoning_effort: 'off' });
    for (const arg of ['--network=none', '--cap-drop=ALL', '--http-proxy=false', '--memory=48g',
        '--security-opt=no-new-privileges', '--read-only', '/example.gguf:/model.gguf:ro',
        'job-model:/run/b4a-model:rw', '--no-ui', '--no-ui-mcp-proxy', '--no-slots'])
        assert.ok(args.includes(arg), arg);
    assert.equal(args[args.indexOf('--host') + 1], '/run/b4a-model/llama.sock');
    assert.ok(!args.some(arg => /^(-p|--publish|--tools|--api-key|--service-sock)/.test(arg)));
    for (const value of [0, -1, 1.1, 97, NaN]) assert.throws(() => modelArgs('/file', 'model', value));
});

function model() {
    return {
        HostConfig: { ReadonlyRootfs: true, SecurityOpt: ['no-new-privileges'], NetworkMode: 'none' },
        NetworkSettings: { Networks: {} }, EffectiveCaps: [],
        Config: { User: '10002:10002', Env: ['LLAMA_ARG_HOST=/run/b4a-model/llama.sock'] },
        Mounts: [
            { Type: 'bind', Destination: '/model.gguf', RW: false },
            { Type: 'volume', Destination: '/run/b4a-model', RW: true, Name: 'job-model' },
        ],
    };
}

test('runtime inspection rejects changes to privileges, mounts, credentials or networking', () => {
    checkContainer(model(), 'llama', 'job');
    const podman = model();
    podman.NetworkSettings.Networks.none = {};
    checkContainer(podman, 'llama', 'job');
    podman.NetworkSettings.Networks.other = {};
    assert.throws(() => checkContainer(podman, 'llama', 'job'));
    for (const change of [
        m => m.HostConfig.ReadonlyRootfs = false,
        m => m.HostConfig.Privileged = true,
        m => m.HostConfig.SecurityOpt = [],
        m => m.HostConfig.Devices = ['/dev/example'],
        m => m.HostConfig.NetworkMode = 'bridge',
        m => m.HostConfig.PortBindings = { '5000/tcp': [] },
        m => m.EffectiveCaps.push('CAP_SYS_ADMIN'),
        m => m.Config.User = '0:0',
        m => m.NetworkSettings.Networks.extra = {},
        m => m.Mounts[0].RW = true,
        m => m.Mounts[1].Name = 'job-agent',
        m => m.Mounts.push({ Destination: '/run/podman/podman.sock' }),
        m => m.Config.Env.push('HTTPS_PROXY=proxy'),
        m => m.Config.Env.push('BROKER_URL=local'),
        m => m.Config.Env.push('PROVIDER_API_KEY=dummy'),
    ]) {
        const inspected = model();
        change(inspected);
        assert.throws(() => checkContainer(inspected, 'llama', 'job'), /Isolation|Unexpected/, String(change));
    }
});

test('Worker is limited to its own private pool and the agent to the read-only broker volume', () => {
    const worker = model();
    worker.Mounts = [];
    worker.Config.User = '10008:10008';
    worker.HostConfig.NetworkMode = 'bridge';
    worker.NetworkSettings.Networks['job-pool'] = {};
    checkContainer(worker, 'worker', 'job');
    worker.NetworkSettings.Networks.other = {};
    assert.throws(() => checkContainer(worker, 'worker', 'job'));
    const client = model();
    client.Config.User = '10001:10002';
    client.Mounts = [{ Type: 'volume', Destination: '/run/b4a-agent', Name: 'job-agent', RW: false }];
    checkContainer(client, 'client', 'job');
    client.Mounts[0].RW = true;
    assert.throws(() => checkContainer(client, 'client', 'job'));
});

test('the single task grant pins all arguments; a missing slot cannot create a broader grant', () => {
    const env = brokerEnv({}, 'test-task', 'TextInput');
    assert.equal(env.AgentIngress__SocketOnly, 'true');
    assert.equal(env.FunctionPool__StrictMode, 'true');
    assert.equal(env.WorkerAuth__Enforce, 'true');
    assert.equal(env.LlmProxy__Provider, 'llama-isolated');
    assert.equal(env.LlmProxy__SupportsToolCalling, 'false');
    assert.equal(env.LlmProxy__AllowModelOverride, 'false');
    assert.equal(env.LlmProxy__BaseUrl, '');
    assert.equal(env.LlmProxy__ApiKey, '');
    const runtime = JSON.parse(env.DevelopmentSeed__RuntimeDescriptor);
    assert.deepEqual(runtime.capability_grants, [{
        capability_id: 'generation.catalog.query', quota: 1, quota_scope: 'task',
        scope: {
            routes: ['query_component_catalog'],
            confirmed_payload: {
                route: 'query_component_catalog', args: { section: 'component', name: 'TextInput' }, project_root: '',
            },
        },
    }]);
    for (const name of [undefined, '', '../data', 'TextInput\nexecute']) {
        assert.throws(() => brokerEnv({}, 'task', name), /confirmed/);
    }
});

test('only a complete exact slot may pass from inference into the frozen request', () => {
    const reply = { content: 'TextInput\n', done: true, toolCalls: [] };
    assert.equal(validateAnswer(reply, 'TextInput'), 'TextInput');
    for (const edit of [{ done: false }, { toolCalls: [{}] }, { toolCalls: null }, { content: 'BasicButton' },
        { content: 'TextInput\n{"action":"other"}' }, { content: { name: 'TextInput' } }]) {
        assert.throws(() => validateAnswer({ ...reply, ...edit }, 'TextInput'), /Unexpected model slot/);
    }
});
