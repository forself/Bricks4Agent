'use strict';

// A bounded workload for the isolated stack. The model supplies one value,
// never an action, path, recipient, or authorization decision.
const { GovernedExecutor } = require('../lib/governed-executor');
const { existsSync, readFileSync } = require('node:fs');
const http = require('node:http');
const assert = require('node:assert/strict');
const { setTimeout: delay } = require('node:timers/promises');

function validateAnswer(answer, expected) {
    if (!Array.isArray(answer?.toolCalls) || answer.toolCalls.length || typeof answer.content !== 'string' ||
        answer.content.trim() !== expected || answer.done !== true) {
        throw new Error('Unexpected model slot; no tool was called.');
    }
    return expected;
}

function status(path) {
    return new Promise((resolve, reject) => {
        const req = http.get({
            socketPath: '/run/b4a-agent/broker.sock', path, headers: { Host: 'broker:5000' },
            signal: AbortSignal.timeout(3000),
        }, response => {
            response.resume();
            resolve(response.statusCode);
        });
        req.on('error', reject);
    });
}

async function run(env) {
    const name = env.CATALOG_COMPONENT;
    assert.match(name, /^[A-Za-z][A-Za-z0-9_]{0,63}$/);
    assert.equal(env.BROKER_SOCKET_ONLY, '1');
    assert.equal(process.getuid(), 10001);
    for (const file of ['/model.gguf', '/run/b4a-model/llama.sock', '/data/broker.db', '/var/run/docker.sock'])
        assert.equal(existsSync(file), false);
    assert.deepEqual(Object.keys(require('node:os').networkInterfaces()).filter(n => n !== 'lo'), []);
    assert.match(readFileSync('/proc/self/status', 'utf8'), /^CapEff:\s+0+$/m);
    assert.equal(await status('/line-admin.html'), 404);
    assert.equal(await status('/api/v1/local-admin/status'), 404);
    console.log('Agent: no network or model mount; admin ingress denied.');

    const agent = new GovernedExecutor({
        brokerUrl: env.BROKER_URL, brokerPubKey: env.BROKER_PUB_KEY,
        principalId: env.BROKER_PRINCIPAL_ID, taskId: env.BROKER_TASK_ID,
        roleId: env.BROKER_ROLE_ID, registrationSecret: env.BROKER_REGISTRATION_SECRET,
    });
    try {
        await agent.init();
        assert.deepEqual(agent.getAllowedToolNames(), ['query_component_catalog']);
        assert.deepEqual(agent.getAllowedCapabilityIds(), ['generation.catalog.query']);
        const outcome = { returnOutcome: true };
        assert.equal((await agent.executeTool('read_file', { path: 'README.md' }, outcome)).status, 'denied');
        // Exercise the Broker boundary with a well-formed, in-route request for the wrong slot.
        const changed = name === 'BasicButton' ? 'TextInput' : 'BasicButton';
        const blocked = await agent.executeTool('query_component_catalog', { section: 'component', name: changed }, outcome);
        assert.equal(blocked.status, 'denied');
        assert.match(blocked.content, /confirmed work package/);
        assert.equal(agent.runtimeSpec.provider, 'llama-isolated');
        assert.equal(agent.resolveModel(), 'b4a-local');
        assert.equal(agent.runtimeSpec.allowModelOverride, false);
        const deadline = Date.now() + 300000;
        while (!(await agent.healthCheck())) {
            if (Date.now() >= deadline) throw new Error('Isolated inference is not ready.');
            await delay(1000);
        }
        const answer = await agent.chat({
            messages: [
                { role: 'system', content: 'Reply with the exact input string unchanged. For example, if the input is DataTable, output DataTable. Always preserve capitalization.' },
                { role: 'user', content: name },
            ],
        });
        const confirmed = validateAnswer(answer, name);
        console.log('Broker: isolated model returned the confirmed component slot.');
        const response = await agent.executeTool('query_component_catalog', { section: 'component', name: confirmed }, outcome);
        assert.equal(response.status, 'succeeded');
        const data = JSON.parse(response.content);
        assert.equal(data.ok, true);
        assert.equal(data.section, 'component');
        assert.equal(data.content.registry_name, confirmed);
        assert.match(data.catalog_sha256, /^[a-f0-9]{64}$/i);
        // A new idempotency key must not grant a second execution for the same task.
        const replay = await agent.executeTool('query_component_catalog', { section: 'component', name: confirmed }, outcome);
        assert.equal(replay.status, 'denied');
        assert.match(replay.content, /quota exhausted/i);
        console.log(JSON.stringify({ component: confirmed, category: data.content.category,
            kind: data.content.kind, catalog_sha256: data.catalog_sha256 }));
    } finally {
        await agent.close();
    }
}

if (require.main === module) {
    run(process.env).catch(error => {
        // Never print a raw response, the prompt, or an encrypted envelope.
        console.log('Isolated catalog failed:', error.name, error.code || '', error.stack?.split('\n').find(s => s.includes('isolated-catalog.js:')));
        process.exitCode = 1;
    });
}
module.exports = { validateAnswer };
