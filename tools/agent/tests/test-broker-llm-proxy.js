#!/usr/bin/env node
'use strict';

const assert = require('assert');
const http = require('http');
const net = require('net');
const os = require('os');
const path = require('path');
const fs = require('fs');
const crypto = require('crypto');
const { spawn } = require('child_process');

const { AgentLoop } = require('../lib/agent-loop');
const { BrokerClient } = require('../lib/broker-client');

const ROOT = path.resolve(__dirname, '..', '..', '..');
const TEST_PRINCIPAL_ID = 'prn_dev_test';
const TEST_TASK_ID = 'task_dev_test';
const TEST_ROLE_ID = 'role_admin';
const TEST_MODEL = 'proxy-test-model';
// The only final answer a governed run accepts (tools/agent/lib/governed-response.js).
const FINAL_COMPLETED = '{"type":"final","code":"completed"}';
const OLLAMA_TOOL_CALL_PROBE = 'ollama-tool-call-shape-probe';
// Seeded registration secret for this run (the broker stores only its hash).
const TEST_REGISTRATION_SECRET = crypto.randomBytes(32).toString('base64url');
const TEST_RUNTIME_DESCRIPTOR = JSON.stringify({
    llm: {
        default_model: TEST_MODEL,
        allow_model_override: false,
        supports_tool_calling: true,
        streaming_enabled: false,
    },
    capability_grants: [
        {
            capability_id: 'file.read',
            scope: {
                paths: [ROOT],
                routes: ['read_file'],
            },
            quota: 2,
        },
    ],
});

function createForbiddenDirectProvider() {
    return {
        name: 'forbidden-direct-provider',
        baseUrl: 'http://direct-provider.invalid',
        async healthCheck() {
            throw new Error('direct provider must not be used in broker-mediated governed mode');
        },
        supportsToolCalling() {
            throw new Error('direct provider must not be used in broker-mediated governed mode');
        },
        async chat() {
            throw new Error('direct provider must not be used in broker-mediated governed mode');
        },
        async listModels() {
            throw new Error('direct provider must not be used in broker-mediated governed mode');
        },
    };
}

async function getFreePort() {
    return await new Promise((resolve, reject) => {
        const server = net.createServer();
        server.on('error', reject);
        server.listen(0, '127.0.0.1', () => {
            const { port } = server.address();
            server.close(() => resolve(port));
        });
    });
}

function readJson(req) {
    return new Promise((resolve, reject) => {
        let data = '';
        req.on('data', (chunk) => { data += chunk; });
        req.on('end', () => {
            try {
                resolve(data ? JSON.parse(data) : {});
            } catch (error) {
                reject(error);
            }
        });
        req.on('error', reject);
    });
}

async function startFakeOllamaServer() {
    const port = await getFreePort();
    const captured = {
        chatBodies: [],
    };

    const server = http.createServer(async (req, res) => {
        try {
            if (req.method === 'GET' && req.url === '/') {
                res.writeHead(200, { 'Content-Type': 'text/plain' });
                res.end('ok');
                return;
            }

            if (req.method === 'GET' && req.url === '/api/tags') {
                res.writeHead(200, { 'Content-Type': 'application/json' });
                res.end(JSON.stringify({
                    models: [
                        { name: TEST_MODEL, size: 123456 },
                    ],
                }));
                return;
            }

            if (req.method === 'POST' && req.url === '/api/chat') {
                const body = await readJson(req);
                captured.chatBodies.push(body);
                const last = Array.isArray(body.messages) ? body.messages[body.messages.length - 1] : null;
                // The probe message gets what Ollama itself returns for a tool call: function.index, no id,
                // and a sentence next to the call. Every other request ends the run with the fixed governed reply.
                const message = last && last.role === 'user' && last.content === OLLAMA_TOOL_CALL_PROBE
                    ? {
                        content: 'I will read the file first.',
                        tool_calls: [{ function: { index: 0, name: 'read_file', arguments: { path: 'README.md' } } }],
                        thinking: '',
                    }
                    : {
                        content: FINAL_COMPLETED,
                        tool_calls: [],
                        thinking: '',
                    };
                res.writeHead(200, { 'Content-Type': 'application/json' });
                res.end(JSON.stringify({
                    model: body.model,
                    message,
                    total_duration: 1,
                    eval_count: 2,
                }));
                return;
            }

            res.writeHead(404, { 'Content-Type': 'application/json' });
            res.end(JSON.stringify({ error: 'not found' }));
        } catch (error) {
            res.writeHead(500, { 'Content-Type': 'application/json' });
            res.end(JSON.stringify({ error: error.message }));
        }
    });

    await new Promise((resolve, reject) => {
        server.on('error', reject);
        server.listen(port, '127.0.0.1', resolve);
    });

    return {
        port,
        captured,
        async close() {
            await new Promise((resolve) => server.close(resolve));
        },
    };
}

function sleep(ms) {
    return new Promise((resolve) => setTimeout(resolve, ms));
}

/** The jti claim of a scoped token (the broker issues JWTs). */
function tokenJti(token) {
    const payload = JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString('utf8'));
    return payload.jti;
}

/** The system epoch claim of a scoped token (the governed executor compares it when it registers again). */
function tokenEpoch(token) {
    const payload = JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString('utf8'));
    return Number(payload.epoch);
}

async function removeDirWithRetry(targetPath, attempts = 20, delayMs = 250) {
    let lastError = null;
    for (let index = 0; index < attempts; index += 1) {
        try {
            fs.rmSync(targetPath, { recursive: true, force: true });
            return;
        } catch (error) {
            lastError = error;
            if (!['EBUSY', 'EPERM', 'ENOTEMPTY'].includes(error.code)) {
                throw error;
            }
            await sleep(delayMs);
        }
    }

    if (lastError) {
        throw lastError;
    }
}

async function runProcess(command, args, env = process.env) {
    return await new Promise((resolve, reject) => {
        const child = spawn(command, args, {
            cwd: ROOT,
            env,
            stdio: ['ignore', 'pipe', 'pipe'],
        });

        let stdout = '';
        let stderr = '';

        child.stdout.on('data', (chunk) => {
            stdout += chunk.toString();
        });
        child.stderr.on('data', (chunk) => {
            stderr += chunk.toString();
        });
        child.on('error', reject);
        child.on('close', (code) => {
            resolve({ code, stdout, stderr });
        });
    });
}

async function buildBrokerProject() {
    const result = await runProcess('dotnet', [
        'build',
        '--nologo',
        '-v',
        'q',
        '-m:1',
        '/nodeReuse:false',
        'packages/csharp/broker/Broker.csproj',
    ]);

    if (result.code !== 0) {
        throw new Error(`Broker build failed.\n${result.stdout}\n${result.stderr}`);
    }
}

async function signBrokerRuntimeIfAvailable() {
    if (process.platform !== 'win32') {
        return;
    }

    const signingScript = path.join(ROOT, 'tools', 'windows-signing', 'Sign-BricksAssemblies.ps1');
    if (!fs.existsSync(signingScript)) {
        return;
    }

    const result = await runProcess('powershell', [
        '-NoProfile',
        '-ExecutionPolicy',
        'Bypass',
        '-File',
        signingScript,
    ]);

    if (result.code !== 0) {
        throw new Error(`Broker runtime signing failed.\n${result.stdout}\n${result.stderr}`);
    }
}

async function waitForHealth(url, timeoutMs, logs) {
    const startedAt = Date.now();
    while (Date.now() - startedAt < timeoutMs) {
        try {
            const response = await fetch(url, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({}),
            });
            if (response.ok) {
                return;
            }
        } catch (_) {
            // keep polling
        }
        await sleep(500);
    }

    throw new Error(`Broker did not become healthy in time.\n${logs.stdout}\n${logs.stderr}`);
}

async function startBroker(brokerPort, upstreamPort, brokerPrivateKeyBase64) {
    const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'broker-llm-proxy-'));
    const dbPath = path.join(tempDir, 'broker.db');
    const logs = { stdout: '', stderr: '' };

    const child = spawn('dotnet', [
        'run',
        '--no-build',
        '--no-launch-profile',
        '--project',
        'packages/csharp/broker/Broker.csproj',
    ], {
        cwd: ROOT,
        env: {
            ...process.env,
            ASPNETCORE_URLS: `http://127.0.0.1:${brokerPort}`,
            Database__Path: dbPath,
            HighLevelCoordinator__AccessRoot: path.join(tempDir, 'workspaces'),
            LineChatGateway__Enabled: 'false',
            Broker__ScopedToken__Secret: 'THIS_IS_A_TEST_SECRET_WITH_32_BYTES_MIN',
            Broker__Encryption__MasterKeyBase64: crypto.randomBytes(32).toString('base64'),
            Broker__Encryption__EcdhPrivateKeyBase64: brokerPrivateKeyBase64,
            LlmProxy__Enabled: 'true',
            LlmProxy__Provider: 'ollama',
            LlmProxy__BaseUrl: `http://127.0.0.1:${upstreamPort}`,
            LlmProxy__DefaultModel: TEST_MODEL,
            LlmProxy__AllowModelOverride: 'false',
            LlmProxy__SupportsToolCalling: 'true',
            LlmProxy__StreamingEnabled: 'false',
            Embedding__Enabled: 'false',
            RagSeed__Enabled: 'false',
            LineChatGateway__RagEnabled: 'false',
            DevelopmentSeed__Enabled: 'true',
            DevelopmentSeed__PrincipalId: TEST_PRINCIPAL_ID,
            DevelopmentSeed__DisplayName: 'Development Test Principal',
            DevelopmentSeed__TaskId: TEST_TASK_ID,
            DevelopmentSeed__TaskType: 'analysis',
            DevelopmentSeed__AssignedRoleId: TEST_ROLE_ID,
            DevelopmentSeed__RegistrationSecret: TEST_REGISTRATION_SECRET,
            DevelopmentSeed__RuntimeDescriptor: TEST_RUNTIME_DESCRIPTOR,
        },
        stdio: ['ignore', 'pipe', 'pipe'],
    });

    child.stdout.on('data', (chunk) => {
        logs.stdout += chunk.toString();
    });
    child.stderr.on('data', (chunk) => {
        logs.stderr += chunk.toString();
    });

    await waitForHealth(`http://127.0.0.1:${brokerPort}/api/v1/health`, 60000, logs);

    return {
        logs,
        tempDir,
        child,
        async stop() {
            if (!child.killed) {
                child.kill();
            }
            await Promise.race([
                new Promise((resolve) => child.once('exit', resolve)),
                sleep(5000),
            ]);
            await removeDirWithRetry(tempDir);
        },
    };
}

async function main() {
    const upstream = await startFakeOllamaServer();
    const brokerPort = await getFreePort();
    const { privateKey, publicKey } = crypto.generateKeyPairSync('ec', {
        namedCurve: 'P-256',
        privateKeyEncoding: { type: 'pkcs8', format: 'der' },
        publicKeyEncoding: { type: 'spki', format: 'der' },
    });

    await buildBrokerProject();
    await signBrokerRuntimeIfAvailable();

    const broker = await startBroker(
        brokerPort,
        upstream.port,
        Buffer.from(privateKey).toString('base64')
    );

    try {
        const mismatchClient = new BrokerClient(
            `http://127.0.0.1:${brokerPort}`,
            Buffer.from(publicKey).toString('base64')
        );
        // Without the registration secret, or with a wrong one, registration is refused with the same 401.
        for (const secret of [undefined, crypto.randomBytes(32).toString('base64url')]) {
            const noCredentialClient = new BrokerClient(
                `http://127.0.0.1:${brokerPort}`,
                Buffer.from(publicKey).toString('base64')
            );
            await assert.rejects(
                () => noCredentialClient.registerSession(TEST_PRINCIPAL_ID, TEST_TASK_ID, TEST_ROLE_ID, secret),
                (error) => error.status === 401 && error.brokerMessage === 'Registration rejected.'
            );
        }

        // With the secret, the task and role rules still apply.
        await assert.rejects(
            () => mismatchClient.registerSession(TEST_PRINCIPAL_ID, TEST_TASK_ID, 'role_reader', TEST_REGISTRATION_SECRET),
            /task-assigned role/i
        );

        const agent = new AgentLoop({
            model: 'user-requested-model',
            provider: createForbiddenDirectProvider(),
            projectRoot: ROOT,
            stream: false,
            noConfirm: true,
            verbose: false,
            governed: {
                brokerUrl: `http://127.0.0.1:${brokerPort}`,
                brokerPubKey: Buffer.from(publicKey).toString('base64'),
                principalId: TEST_PRINCIPAL_ID,
                taskId: TEST_TASK_ID,
                roleId: TEST_ROLE_ID,
                registrationSecret: TEST_REGISTRATION_SECRET,
            },
        });

        await agent.init();

        assert.strictEqual(agent.provider.name, 'broker-governed');
        assert.strictEqual(agent.model, TEST_MODEL);
        assert.deepStrictEqual(
            agent.getAvailableToolDefinitions().map((definition) => definition.function.name),
            ['read_file']
        );
        const promptContext = agent.getGovernedPromptContext();
        assert.strictEqual(promptContext.runtimeSpec.assignedRoleId, TEST_ROLE_ID);
        assert.deepStrictEqual(promptContext.runtimeSpec.capabilityIds, ['file.read']);

        const prompt = agent.messages[0].content;
        // The prompt goes to the model provider: it may show only a placeholder for the secret.
        assert(!prompt.includes(TEST_REGISTRATION_SECRET), 'the system prompt must not contain the registration secret');
        assert(!JSON.stringify(promptContext).includes(TEST_REGISTRATION_SECRET), 'the prompt context must not contain the registration secret');
        assert(prompt.includes(`/api/v1/runtime/spec`));
        assert(prompt.includes(`/api/v1/llm/chat`));
        assert(prompt.includes(`"model": "${TEST_MODEL}"`));

        const models = await agent.provider.listModels();
        assert.deepStrictEqual(models.map((item) => item.name), [TEST_MODEL]);

        // A governed run ends with the fixed JSON reply; the upstream's answer is passed through the broker unchanged.
        const reply = await agent.send('This is a proxy test. Do not call a tool. Finish the run.');
        assert.strictEqual(reply, FINAL_COMPLETED);

        assert.strictEqual(upstream.captured.chatBodies.length, 1);
        assert.strictEqual(upstream.captured.chatBodies[0].model, TEST_MODEL);
        assert.strictEqual(upstream.captured.chatBodies[0].stream, false);

        // Ollama's own tool call shape passes the broker as it is (function.index, no id): the executor keeps
        // the name and arguments, generates the id, and drops the sentence sent next to the call.
        const shaped = await agent.provider.chat({
            model: TEST_MODEL,
            messages: [{ role: 'user', content: OLLAMA_TOOL_CALL_PROBE }],
            tools: agent.getAvailableToolDefinitions(),
        });
        assert.deepStrictEqual(shaped.toolCalls, [
            { id: 'governed_call_1', function: { name: 'read_file', arguments: { path: 'README.md' } } },
        ]);
        assert.strictEqual(shaped.content, '');
        assert.strictEqual(upstream.captured.chatBodies.length, 2);

        const denied = await agent.governedExecutor.executeTool('run_command', { command: 'dir' }, {
            projectRoot: ROOT,
            noConfirm: true,
            verbose: false,
        });
        assert(denied.includes('capability denied'));

        // Heartbeat renews the scoped token for the same session.
        const executor = agent.governedExecutor;
        const client = executor.client;
        const firstSessionId = client.sessionId;
        const firstToken = client.scopedToken;
        assert(Date.parse(client.tokenExpiresAt) > Date.now(), 'registration reports when the token expires');
        const heartbeat = await client.heartbeat();
        assert.strictEqual(heartbeat.success, true);
        assert.strictEqual(heartbeat.data.session_id, firstSessionId);
        assert.notStrictEqual(client.scopedToken, firstToken);
        assert.notStrictEqual(tokenJti(client.scopedToken), tokenJti(firstToken));
        assert(Date.parse(heartbeat.data.session_expires_at) > Date.now());

        // With the previous token revoked, requests still succeed: they carry the renewed one.
        const revokeToken = await client._encryptedPost('/api/v1/admin/revoke', {
            target_type: 'token',
            target_id: tokenJti(firstToken),
            reason: 'llm proxy test: previous token',
        });
        assert.strictEqual(revokeToken.success, true);
        const grantsAfterRenewal = await client.listGrants();
        assert.deepStrictEqual(grantsAfterRenewal.data.map((grant) => grant.capabilityId), ['file.read']);

        // A token presented over another session's channel is refused.
        const otherClient = new BrokerClient(
            `http://127.0.0.1:${brokerPort}`,
            Buffer.from(publicKey).toString('base64')
        );
        // The same registration secret registers a second session (as a restarted container would).
        await otherClient.registerSession(TEST_PRINCIPAL_ID, TEST_TASK_ID, TEST_ROLE_ID, TEST_REGISTRATION_SECRET);
        const otherToken = otherClient.scopedToken;
        otherClient.scopedToken = client.scopedToken;
        await assert.rejects(() => otherClient.listGrants(), (error) => error.status === 401);
        otherClient.scopedToken = otherToken;
        await otherClient.closeSession('llm proxy test: second session');

        // Once the session is revoked, the governed executor registers again (once) and carries on.
        const revokeSession = await client._encryptedPost('/api/v1/admin/revoke', {
            target_type: 'session',
            target_id: firstSessionId,
            reason: 'llm proxy test: session',
        });
        assert.strictEqual(revokeSession.success, true);
        const modelsAfterRevoke = await agent.provider.listModels();
        assert.deepStrictEqual(modelsAfterRevoke.map((item) => item.name), [TEST_MODEL]);
        assert.notStrictEqual(executor.client.sessionId, firstSessionId);
        assert.notStrictEqual(executor.sessionInfo.sessionId, firstSessionId);
        assert.deepStrictEqual(executor.getAllowedCapabilityIds(), ['file.read']);

        // Kill switch: the running agent stops for good and does not register again (the kill switch is an
        // emergency stop, not something a running agent recovers from). It invalidates tokens only: a newly
        // started process can still register with a valid credential; revoking the credential stops that.
        const clientBeforeKill = executor.client;
        const sessionBeforeKill = executor.sessionInfo.sessionId;
        const epochBeforeKill = tokenEpoch(executor.client.scopedToken);
        assert(Number.isInteger(epochBeforeKill), 'scoped tokens carry the system epoch');
        const killSwitch = await executor.client._encryptedPost('/api/v1/admin/kill-switch', {
            reason: 'llm proxy test: kill switch',
        });
        assert.strictEqual(killSwitch.success, true);
        await assert.rejects(() => agent.provider.listModels(), (error) => /session ended/.test(error.message));
        assert.strictEqual(executor.terminated, true);
        assert(/kill switch/.test(executor.terminationReason), executor.terminationReason);
        assert.strictEqual(await executor._heartbeatOnce(), false);
        const afterKill = await executor.executeTool('read_file', { path: 'README.md' }, {
            projectRoot: ROOT,
            noConfirm: true,
            verbose: false,
        });
        assert(afterKill.includes('session ended'), afterKill);
        assert.strictEqual(executor.client, clientBeforeKill, 'the executor must not register again after the kill switch');
        assert.strictEqual(executor.sessionInfo.sessionId, sessionBeforeKill);

        const restarted = new BrokerClient(
            `http://127.0.0.1:${brokerPort}`,
            Buffer.from(publicKey).toString('base64')
        );
        await restarted.registerSession(TEST_PRINCIPAL_ID, TEST_TASK_ID, TEST_ROLE_ID, TEST_REGISTRATION_SECRET);
        assert.notStrictEqual(restarted.sessionId, sessionBeforeKill);
        // A token issued after the kill switch carries a later epoch: an executor that only sees an expired-token
        // 401 (for example after being suspended) recognises the kill switch when it registers again.
        assert(tokenEpoch(restarted.scopedToken) > epochBeforeKill, 'the kill switch advances the epoch in new tokens');
        const grantsAfterKill = await restarted.listGrants();
        assert.deepStrictEqual(grantsAfterKill.data.map((grant) => grant.capabilityId), ['file.read']);
        await restarted.closeSession('llm proxy test: process started after the kill switch');

        await agent.close();

        // Nothing the broker logged may contain the registration secret, and the upstream model never saw it.
        assert(!broker.logs.stdout.includes(TEST_REGISTRATION_SECRET), 'broker stdout must not contain the registration secret');
        assert(!broker.logs.stderr.includes(TEST_REGISTRATION_SECRET), 'broker stderr must not contain the registration secret');
        assert(!JSON.stringify(upstream.captured).includes(TEST_REGISTRATION_SECRET), 'the upstream model must not receive the registration secret');
        console.log('Broker LLM proxy integration test passed.');
    } finally {
        await broker.stop();
        await upstream.close();
    }
}

main().catch((error) => {
    console.error(error);
    process.exit(1);
});
