#!/usr/bin/env node
// One request per stack. Only the host orchestrator holds the Podman client.
import { execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { createReadStream, lstatSync, readFileSync, realpathSync } from 'node:fs';
import { isDeepStrictEqual, parseArgs } from 'node:util';
import { availableParallelism, homedir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { generateStackSecrets, REPO_ROOT } from './gen-stack-secrets.mjs';

// CPU server, linux/amd64. No router, MCP bridge, built-in tools or service socket.
export const server = 'ghcr.io/ggml-org/llama.cpp@sha256:7b242620b123cbc1e23550cef5479533e33e11b23dd48eeda4c2af892f1f6ddc';
// Ollama library/qwen4:35b-a3b-q4_K_M, model layer only. The text socket has no image inputs.
export const defaultDigest = 'daea797ee6a0390bb39e5326cc8655400d2adaff038a9ef663991723546af1f5';
const modelThreads = Math.min(16, availableParallelism());
const defaultFile = path.join(process.env.OLLAMA_MODELS || path.join(homedir(), '.ollama', 'models'),
    'blobs', 'sha256-' + defaultDigest);
const images = {
    broker: 'packages/csharp/broker/Containerfile',
    agent: 'tools/agent/Containerfile',
    'generation-worker': 'packages/csharp/workers/generation-worker/Containerfile',
};
const image = name => 'localhost/bricks4agent-' + name + ':isolated';
const modelSocket = '/run/b4a-model/llama.sock';
const agentDir = '/run/b4a-agent';
const hardening = ['--pull=never', '--http-proxy=false', '--read-only', '--read-only-tmpfs=false',
    '--cap-drop=ALL', '--security-opt=no-new-privileges', '--pids-limit=256',
    '--tmpfs=/tmp:rw,noexec,nosuid,nodev,size=96m,mode=1777'];

export async function verifyModel(input, expected) {
    if (!/^[0-9a-f]{64}$/.test(expected) || !path.isAbsolute(input) || !lstatSync(input).isFile())
        throw new Error('Expected a regular absolute GGUF file and a trusted lowercase SHA-256.');
    const file = realpathSync.native(input);
    if (/[:,\r\n]/.test(process.platform === 'win32' ? file.slice(2) : file))
        throw new Error('Invalid mount source.');
    const hash = createHash('sha256');
    let header = false;
    for await (const block of createReadStream(file)) {
        if (!header && !block.subarray(0, 4).equals(Buffer.from('GGUF'))) throw new Error('Not a GGUF file.');
        header = true;
        hash.update(block);
    }
    if (!header || hash.digest('hex') !== expected) throw new Error('GGUF digest mismatch.');
    return file;
}

export function modelArgs(file, volume, memory) {
    if (!Number.isInteger(memory) || memory < 1 || memory > 96) throw new Error('Invalid memory limit (1-96 GiB).');
    return [...hardening, '--cpus=' + modelThreads, '--network=none', '--user=10002:10002', '--memory=' + memory + 'g',
        '--volume', file + ':/model.gguf:ro', '--volume', volume + ':/run/b4a-model:rw',
        '--env', 'LLAMA_ARG_HOST=' + modelSocket,
        server, '--model', '/model.gguf', '--alias', 'b4a-local', '--host', modelSocket,
        '--no-ui', '--no-ui-mcp-proxy', '--no-slots', '--parallel', '1', '--threads', String(modelThreads),
        // Only constrain the slot type. The expected name stays outside the grammar.
        '--reasoning', 'off', '--chat-template-kwargs', '{"enable_thinking":false,"reasoning_effort":"off"}',
        '--grammar', 'root ::= [A-Za-z] [A-Za-z0-9_]{0,63}',
        '--ctx-size', '4096', '--temp', '0', '--no-warmup'];
}

export function brokerEnv(keys, task, component) {
    if (typeof component !== 'string' || !/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(component))
        throw new Error('A confirmed registry name is required.');
    const config = {
        AgentIngress__SocketOnly: 'true', Database__Path: '/data/broker.db',
        HighLevelCoordinator__AccessRoot: '/data/workspaces',
        Broker__ScopedToken__Secret: keys.BROKER_SCOPED_TOKEN_SECRET,
        Broker__Encryption__MasterKeyBase64: keys.BROKER_MASTER_KEY_BASE64,
        Broker__Encryption__EcdhPrivateKeyBase64: keys.BROKER_ECDH_PRIVATE_KEY_BASE64,
        Embedding__Enabled: 'false', RagSeed__Enabled: 'false', HighLevelLlm__Enabled: 'false',
        LineChatGateway__Enabled: 'false', LineMedia__Enabled: 'false',
        FunctionPool__Enabled: 'true', FunctionPool__StrictMode: 'true',
        FunctionPool__ListenPort: '7000', FunctionPool__BindAddress: '0.0.0.0',
        FunctionPool__ContainerManager__Enabled: 'false',
        WorkerAuth__Enforce: 'true',
        LlmProxy__Enabled: 'true', LlmProxy__Provider: 'llama-isolated', LlmProxy__BaseUrl: '',
        LlmProxy__UnixSocketPath: modelSocket, LlmProxy__ApiFormat: 'chat', LlmProxy__ApiKey: '',
        LlmProxy__DefaultModel: 'b4a-local', LlmProxy__AllowModelOverride: 'false',
        LlmProxy__SupportsToolCalling: 'false', LlmProxy__StreamingEnabled: 'false',
        LlmProxy__MaxOutputTokens: '64', LlmProxy__TimeoutSeconds: '240',
        DevelopmentSeed__Enabled: 'true', DevelopmentSeed__TaskId: task, DevelopmentSeed__TaskType: 'code_gen',
        DevelopmentSeed__ActorType: 'AI', DevelopmentSeed__PrincipalId: 'prn_isolated_catalog',
        DevelopmentSeed__AssignedRoleId: 'role_executor', DevelopmentSeed__RegistrationSecret: keys.BROKER_REGISTRATION_SECRET,
        DevelopmentSeed__RegistrationSecretLifetimeHours: '1',
        DevelopmentSeed__RuntimeDescriptor: JSON.stringify({
            llm: { default_model: 'b4a-local', allow_model_override: false, supports_tool_calling: false, streaming_enabled: false },
            capability_grants: [{
                capability_id: 'generation.catalog.query', quota: 1, quota_scope: 'task',
                scope: {
                    routes: ['query_component_catalog'],
                    confirmed_payload: {
                        route: 'query_component_catalog', args: { section: 'component', name: component }, project_root: '',
                    },
                },
            }],
        }),
    };
    // Replace appsettings placeholders; issue the worker only its own credential.
    for (const [index, type, key] of [[0, 'line', 'LINE_WORKER'], [1, 'file', 'FILE_WORKER'], [2, 'generation', 'GENERATION_WORKER']]) {
        const prefix = 'WorkerAuth__Credentials__' + index;
        config[prefix + '__WorkerType'] = type + '-worker';
        config[prefix + '__KeyId'] = keys[key + '_AUTH_KEY_ID'];
        config[prefix + '__SharedSecret'] = keys[key + '_AUTH_SHARED_SECRET'];
        config[prefix + '__Status'] = type === 'generation' ? 'active' : 'revoked';
    }
    return config;
}

function podman(args, env = {}, timeout = 60000, inherit = false) {
    try {
        return execFileSync('podman', args, { cwd: REPO_ROOT, encoding: 'utf8', windowsHide: true, timeout,
            env: { ...process.env, ...env }, stdio: inherit ? 'inherit' : 'pipe', maxBuffer: 4 * 1024 * 1024 })?.trim();
    } catch (error) {
        // Inspection and logs can contain credentials. Never propagate subprocess stdout/errors wholesale.
        const detail = ['run', 'create', 'volume', 'network'].includes(args[0]) ? error.stderr?.slice(0, 360) : '';
        throw new Error('podman ' + args[0] + ' failed (' + (error.status ?? error.code) + '). ' + (detail || ''));
    }
}

function envArgs(env) {
    return Object.keys(env).flatMap(key => ['--env', key]);
}

// Check the resolved runtime configuration before starting the untrusted process.
export function checkContainer(item, role, id) {
    const policy = item.HostConfig;
    const mounts = {
        llama: [['bind', '/model.gguf', false], ['volume', '/run/b4a-model', true, id + '-model']],
        client: [['volume', agentDir, false, id + '-agent']],
        broker: [['volume', agentDir, true, id + '-agent'], ['volume', '/run/b4a-model', false, id + '-model']],
        worker: [],
    }[role];
    const user = { llama: '10002:10002', broker: '10002:10002', client: '10001:10002', worker: '10008:10008' }[role];
    const offline = role === 'llama' || role === 'client';
    const networks = Object.keys(item.NetworkSettings.Networks || {});
    if (!mounts || !policy.ReadonlyRootfs || policy.Privileged || !policy.SecurityOpt.includes('no-new-privileges') ||
        item.EffectiveCaps?.length || policy.CapAdd?.length || policy.Devices?.length || item.Config.User !== user ||
        Object.keys(policy.PortBindings || {}).length || policy.PublishAllPorts ||
        (offline ? policy.NetworkMode !== 'none' || networks.some(net => net !== 'none') :
            networks.length !== 1 || networks[0] !== id + '-pool') ||
        item.Mounts.length !== mounts.length || !mounts.every(([type, dest, rw, name]) =>
            item.Mounts.some(m => m.Type === type && m.Destination === dest && m.RW === rw && (!name || m.Name === name)))) {
        throw new Error('Isolation policy not applied: ' + role);
    }
    if (role === 'llama' && item.Config.Env.some(pair => /^(?:BROKER_|WORKER_|[^=]*(?:PROXY|SECRET|TOKEN|API_KEY|PASSWORD)[^=]*=)/i.test(pair)))
        throw new Error('Unexpected model credentials or proxy.');
}

export function catalogReference(component) {
    const bytes = readFileSync(path.join(REPO_ROOT, 'packages/javascript/browser/ui_components/metadata/component-catalog.json'));
    const entry = JSON.parse(bytes).components.find(item => item.registry_name === component);
    if (!entry) throw new Error('Unknown component in the local registry.');
    return { component, category: entry.category, kind: entry.kind,
        catalog_sha256: createHash('sha256').update(bytes).digest('hex') };
}

async function runStack(file, expected, memory) {
    const { component } = expected;
    const id = 'b4a-iso-' + randomUUID().slice(0, 12);
    const network = id + '-pool';
    const model = id + '-model';
    const agent = id + '-agent';
    const keys = generateStackSecrets();
    const cleanup = [];
    function create(args, drop, env) {
        podman(args, env);
        cleanup.unshift(drop);
    }
    function start(name, args, env = {}) {
        const fullName = id + '-' + name;
        create(['create', '--name', fullName, ...envArgs(env), ...args], ['rm', '-f', fullName], env);
        checkContainer(JSON.parse(podman(['inspect', fullName]))[0], name, id);
        podman(['start', fullName]);
        return fullName;
    }
    try {
        create(['network', 'create', '--internal', network], ['network', 'rm', network]);
        if (JSON.parse(podman(['network', 'inspect', network]))[0].internal !== true)
            throw new Error('Expected a private Worker network.');
        for (const vol of [model, agent]) {
            create(['volume', 'create', '--uid', '10002', '--gid', '10002', vol], ['volume', 'rm', vol]);
        }
        const inference = start('llama', modelArgs(file, model, memory));
        const broker = start('broker', [...hardening, '--cpus=4', '--user=10002:10002', '--memory=1g', '--network', network,
            '--network-alias=broker', '--tmpfs=/data:rw,nosuid,nodev,noexec,mode=1777,size=256m',
            '--volume', model + ':/run/b4a-model:ro', '--volume', agent + ':' + agentDir + ':rw', image('broker')],
        brokerEnv(keys, id, component));
        const worker = start('worker', [...hardening, '--cpus=4', '--user=10008:10008', '--memory=768m', '--network', network,
            '--tmpfs=/out:rw,nosuid,nodev,noexec,mode=1777,size=64m', image('generation-worker')], {
            WORKER_Worker__BrokerHost: 'broker', WORKER_Worker__BrokerPort: '7000',
            WORKER_Worker__Auth__WorkerType: 'generation-worker',
            WORKER_Worker__Auth__KeyId: keys.GENERATION_WORKER_AUTH_KEY_ID,
            WORKER_Worker__Auth__SharedSecret: keys.GENERATION_WORKER_AUTH_SHARED_SECRET,
        });
        const deadline = Date.now() + 90000;
        while (!podman(['logs', worker]).includes('connected and registered')) {
            for (const name of [broker, worker, inference]) {
                if (podman(['inspect', '--format', '{{.State.Status}}', name]) !== 'running') {
                    throw new Error(name + ' stopped during startup.');
                }
            }
            if (Date.now() > deadline) throw new Error('Generation worker registration timeout.');
            await delay(1000);
        }
        console.log('Broker registered the isolated Generation Worker.');
        const agents = start('client', [...hardening, '--cpus=4', '--network=none', '--memory=512m', '--user=10001:10002',
            '--volume', agent + ':' + agentDir + ':ro', '--entrypoint=node', image('agent'),
            '/app/tools/agent/container/isolated-catalog.js'], {
            BROKER_URL: 'http://broker:5000', BROKER_SOCKET_ONLY: '1',
            BROKER_PUB_KEY: keys.BROKER_ECDH_PUBLIC_KEY_BASE64, BROKER_REGISTRATION_SECRET: keys.BROKER_REGISTRATION_SECRET,
            BROKER_TASK_ID: id, BROKER_PRINCIPAL_ID: 'prn_isolated_catalog', BROKER_ROLE_ID: 'role_executor',
            CATALOG_COMPONENT: component,
        });
        console.log('Verified rootless Podman, read-only filesystems, no published ports and two offline containers.');
        const exit = podman(['wait', agents], {}, 600000);
        const logs = podman(['logs', agents]);
        if (exit !== '0') {
            const line = logs.match(/isolated-catalog\.js:\d+:\d+/)?.[0] ||
                logs.match(/Isolated catalog failed: ([A-Za-z]+Error|Error)/)?.[1];
            throw new Error('Catalog agent exited ' + exit + (line ? ' at ' + line : ''));
        }
        const result = logs.split(/\r?\n/).filter(line => line.startsWith('{"component":'));
        if (result.length !== 1 || !isDeepStrictEqual(JSON.parse(result[0]), expected))
            throw new Error('Worker result does not match the local component catalog. Check the image build.');
        console.log('Broker denied substitution and replay. Worker result matches the local catalog.');
        console.log(JSON.stringify(expected));
    } finally {
        const failures = [];
        for (const args of cleanup) {
            try { podman(args); } catch { failures.push(args.at(-1)); }
        }
        if (failures.length) throw new Error('Cleanup incomplete: ' + failures.join(', '));
    }
}

async function main() {
    const { values } = parseArgs({ options: {
        model: { type: 'string' }, sha256: { type: 'string' }, component: { type: 'string', default: 'TextInput' },
        memory: { type: 'string', default: '48' }, build: { type: 'boolean' },
    } });
    if (!/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(values.component) ||
        (values.model === undefined) !== (values.sha256 === undefined))
        throw new Error('Supply a registry identifier and both --model and --sha256, or neither.');
    const expected = catalogReference(values.component);
    if (podman(['info', '--format', '{{.Host.Security.Rootless}}']) !== 'true') throw new Error('Rootless Podman required.');
    const file = await verifyModel(values.model ?? defaultFile, values.sha256 ?? defaultDigest);
    if (values.build) {
        podman(['pull', server], {}, 600000, true);
        for (const [name, containerfile] of Object.entries(images))
            podman(['build', '--layers', '-t', image(name), '-f', containerfile, '.'], {}, 1200000, true);
    }
    await runStack(file, expected, Number(values.memory));
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    main().catch(error => { console.error(error.message); process.exitCode = 1; });
}
