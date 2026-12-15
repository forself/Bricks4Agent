'use strict';

const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const { once } = require('node:events');
const http = require('node:http');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { BrokerClient } = require('../lib/broker-client');

const logicalUrl = 'http://broker:5000';

async function localBroker(t, respond) {
    const name = 'b4a-' + crypto.randomUUID();
    const socket = process.platform === 'win32' ? '\\\\.\\pipe\\' + name : path.join(os.tmpdir(), name);
    const originalMode = process.env.BROKER_SOCKET_ONLY;
    process.env.BROKER_SOCKET_ONLY = '1';
    t.after(() => {
        if (originalMode === undefined) delete process.env.BROKER_SOCKET_ONLY;
        else process.env.BROKER_SOCKET_ONLY = originalMode;
    });
    const fetch = t.mock.method(globalThis, 'fetch', () => assert.fail('Unexpected fetch'));
    const request = http.request;
    t.mock.method(http, 'request', (options, callback) => {
        assert.equal(options.socketPath, '/run/b4a-agent/broker.sock');
        assert.equal(options.host, undefined);
        assert.equal(options.hostname, undefined);
        assert.equal(options.port, undefined);
        assert.equal(options.agent, false);
        return request({ ...options, socketPath: socket }, callback);
    });
    const server = http.createServer(respond);
    server.listen(socket);
    await once(server, 'listening');
    t.after(async () => {
        if (server.listening) {
            server.closeAllConnections();
            await new Promise(resolve => server.close(resolve));
        }
        assert.equal(fetch.mock.callCount(), 0);
    });
    return server;
}

test('health, handshake and every governed operation use only the agent socket', async t => {
    const calls = [];
    await localBroker(t, async (req, res) => {
        calls.push(req.method + ' ' + req.url);
        assert.equal(req.headers.host, 'broker:5000');
        let body = '';
        for await (const chunk of req) body += chunk;
        if (req.method === 'POST') {
            assert.equal(req.headers['content-type'], 'application/json');
            assert.ok(JSON.parse(body).envelope.ciphertext);
            assert.ok(!body.includes('test-registration-secret'));
        }
        res.end(JSON.stringify({ session_id: 'test-session', data: { scoped_token: 'test-token' } }));
    });
    const key = crypto.createECDH('prime256v1').generateKeys().toString('base64');
    const client = new BrokerClient(logicalUrl, key);
    assert.equal(await BrokerClient.socketHealth(), true);
    delete process.env.BROKER_SOCKET_ONLY; // The transport cannot change mid-session.
    await client.registerSession('principal', 'task', 'role', 'test-registration-secret');
    await client.heartbeat();
    await client.listCapabilities();
    await client.listGrants();
    await client.getRuntimeSpec();
    await client.llmHealth();
    await client.llmModels();
    await client.llmChat({ messages: [] });
    await client.submitRequest('test', {}, 'once');
    await client.closeSession();
    assert.deepEqual(calls, [
        'GET /api/v1/health', 'POST /api/v1/sessions/register', 'POST /api/v1/sessions/heartbeat',
        'POST /api/v1/capabilities/list', 'POST /api/v1/grants/list', 'POST /api/v1/runtime/spec',
        'POST /api/v1/llm/health', 'POST /api/v1/llm/models', 'POST /api/v1/llm/chat',
        'POST /api/v1/execution-requests/submit', 'POST /api/v1/sessions/close',
    ]);
});

test('socket errors, redirects and timeouts never select a fallback', async t => {
    let calls = 0;
    const server = await localBroker(t, (req, res) => {
        req.resume();
        calls++;
        if (calls < 3) res.writeHead(307, { Location: 'http://example.invalid/' }).end();
    });
    assert.throws(() => new BrokerClient('http://localhost:5000'), /BROKER_URL/);
    const client = new BrokerClient(logicalUrl);
    await assert.rejects(BrokerClient.socketHealth(), /redirect refused/);
    await assert.rejects(client._postRaw('/api/v1/llm/chat', {}), /redirect refused/);
    assert.equal(calls, 2);
    await assert.rejects(BrokerClient.socketHealth(50), { name: 'AbortError' });
    await new Promise(resolve => server.close(resolve));
    await assert.rejects(BrokerClient.socketHealth(), /ENOENT|ECONNREFUSED/);
    await assert.rejects(client._postRaw('/api/v1/llm/chat', {}), /ENOENT|ECONNREFUSED/);
});

test('both content-length and streamed body limits apply before JSON parsing', async t => {
    await localBroker(t, (req, res) => {
        req.resume();
        if (req.method === 'GET') return res.writeHead(200, { 'Content-Length': 65537 }).flushHeaders();
        res.write(Buffer.alloc(4 * 1024 * 1024));
        res.end(Buffer.alloc(4 * 1024 * 1024 + 1));
    });
    await assert.rejects(BrokerClient.socketHealth(), /response too large/);
    await assert.rejects(new BrokerClient(logicalUrl)._postRaw('/api/v1/llm/chat', {}), /response too large/);
});

test('legacy transport keeps configured URL and error status without opening a socket', async t => {
    await localBroker(t, () => assert.fail('Unexpected socket request'));
    process.env.BROKER_SOCKET_ONLY = '0';
    const client = new BrokerClient('https://legacy.invalid/');
    globalThis.fetch.mock.mockImplementationOnce(async url => {
        assert.equal(url, 'https://legacy.invalid/api/v1/llm/chat');
        return new Response('{"message":"denied"}', { status: 401 });
    });
    await assert.rejects(client._post('/api/v1/llm/chat', {}), { status: 401, brokerMessage: 'denied' });
    globalThis.fetch.mock.resetCalls();
});
