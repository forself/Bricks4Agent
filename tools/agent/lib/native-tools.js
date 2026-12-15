'use strict';

const { MAX_ARGUMENT_DEPTH, exceedsJsonDepth, coerceToolArguments } = require('./tool-arguments');
const { TOOL_DEFINITIONS, isGovernedTool, LOCAL_TOOL_NAMES } = require('./tool-registry');

const MAX_TOOL_CALLS_PER_TURN = 8;
const MAX_TOOL_ARGUMENT_BYTES = 256 * 1024;
const MAX_TOOL_NAME_LENGTH = 128;
const MAX_TOOL_CALL_ID_LENGTH = 128;

/**
 * Native tool calls as the broker passes them on from the model provider. Providers differ in what they add
 * (Ollama sends function.index and may send no id; other formats send an empty id), so only the fields the
 * agent needs are read and everything else is ignored: id, type, function.name and function.arguments.
 * A call without a usable id gets one from nextId. What is malformed or unsafe still rejects the whole
 * response: a non-array, more than MAX_TOOL_CALLS_PER_TURN calls, a call or function that is not an object,
 * a type other than "function", a missing or non-string name, arguments that are neither a JSON object nor
 * a string holding one, and arguments that are too large or too deeply nested.
 */
function normalizeToolCalls(toolCalls, nextId) {
    if (toolCalls === null || toolCalls === undefined) {
        return [];
    }
    if (!Array.isArray(toolCalls)) {
        throw new Error('[Governed] broker returned invalid tool_calls; response rejected');
    }
    if (toolCalls.length > MAX_TOOL_CALLS_PER_TURN) {
        throw new Error('[Governed] broker returned too many tool calls; response rejected');
    }

    const ids = new Set();
    return Array.from(toolCalls, (toolCall) => {
        if (!isPlainObject(toolCall) || !isPlainObject(toolCall.function)) {
            throw new Error('[Governed] broker returned malformed native tool call; response rejected');
        }
        if (toolCall.type !== undefined && toolCall.type !== null && toolCall.type !== 'function') {
            throw new Error('[Governed] broker returned unsupported native tool call type; response rejected');
        }
        const name = toolCall.function.name;
        if (typeof name !== 'string' || name.length > MAX_TOOL_NAME_LENGTH || !/^[a-zA-Z0-9_.-]+$/.test(name)) {
            throw new Error('[Governed] broker returned invalid native tool call name; response rejected');
        }

        // No arguments at all (missing, null or an empty string) is a call without arguments.
        let args = toolCall.function.arguments;
        if (args === undefined || args === null) {
            args = {};
        } else if (typeof args === 'string') {
            if (Buffer.byteLength(args, 'utf8') > MAX_TOOL_ARGUMENT_BYTES) {
                throw new Error('[Governed] broker returned oversized tool arguments; response rejected');
            }
            try {
                args = args.trim() === '' ? {} : JSON.parse(args);
            } catch (_) {
                throw new Error('[Governed] broker returned invalid JSON tool arguments; response rejected');
            }
        }
        if (!isPlainObject(args) || exceedsJsonDepth(args, MAX_ARGUMENT_DEPTH)) {
            throw new Error('[Governed] broker returned invalid tool call arguments; response rejected');
        }
        let serializedArgs;
        try { serializedArgs = JSON.stringify(args); } catch (_) {
            throw new Error('[Governed] broker returned unserializable tool arguments; response rejected');
        }
        if (Buffer.byteLength(serializedArgs, 'utf8') > MAX_TOOL_ARGUMENT_BYTES) {
            throw new Error('[Governed] broker returned oversized tool arguments; response rejected');
        }

        let id = toolCall.id;
        if (id === undefined || id === null || id === '') {
            id = nextId();
        } else if (typeof id !== 'string' || id.length > MAX_TOOL_CALL_ID_LENGTH || /[\s\x00-\x1f\x7f]/.test(id)) {
            throw new Error('[Governed] broker returned invalid native tool call id; response rejected');
        }
        if (ids.has(id)) throw new Error('[Governed] duplicate native tool call id; response rejected');
        ids.add(id);

        return { id, function: { name, arguments: args } };
    });
}

function isPlainObject(value) {
    if (value === null || typeof value !== 'object' || Array.isArray(value)) return false;
    const prototype = Object.getPrototypeOf(value);
    return prototype === Object.prototype || prototype === null;
}

// The registry, not the response or the provider's copy of the offer, defines the schema.
const schemas = new Map(TOOL_DEFINITIONS.map(({ function: fn }) => [fn.name, fn.parameters]));

function matchesSchema(value, schema) {
    switch (schema.type) {
        case 'string':
            return typeof value === 'string' && (!schema.enum || schema.enum.includes(value))
                && (schema.maxLength === undefined || value.length <= schema.maxLength);
        case 'number': return Number.isFinite(value);
        case 'boolean': return typeof value === 'boolean';
        case 'array': return Array.isArray(value) && value.every(item => matchesSchema(item, schema.items));
        case 'object': return isPlainObject(value);
        default: return false;
    }
}

function checkToolArguments(name, args, taskId) {
    const schema = schemas.get(name);
    const invalid = { error: { code: 'ARGUMENT_SCHEMA_INVALID', message: 'Invalid tool arguments.' } };
    if (!schema || !isPlainObject(args) || exceedsJsonDepth(args)) return invalid;
    if (Object.hasOwn(args, 'task_id') && args.task_id !== taskId) return invalid;
    const result = coerceToolArguments(name, args, schema);
    if (result.error) return result;
    if (schema.required.some(key => !Object.hasOwn(result.args, key))) return invalid;
    for (const [key, value] of Object.entries(result.args)) {
        if (!Object.hasOwn(schema.properties, key) || !matchesSchema(value, schema.properties[key])) return invalid;
    }
    if (exceedsJsonDepth(result.args) || Buffer.byteLength(JSON.stringify(result.args)) > MAX_TOOL_ARGUMENT_BYTES) {
        return invalid;
    }
    return result;
}

function modelToolOffer(agent) {
    const executor = agent.governedExecutor;
    const granted = executor?.getAllowedToolNames?.();
    const enabled = agent.useNativeTools && executor?.supportsToolCalling?.() !== false;
    const tools = enabled ? agent.toolDefinitions.filter(({ function: fn }) =>
        executor ? isGovernedTool(fn.name) && (!granted || granted.includes(fn.name))
            : LOCAL_TOOL_NAMES.includes(fn.name)) : [];
    return { tools, names: new Set(tools.map(tool => tool.function.name)) };
}

// Preflight the entire turn before recording it or running its first call. Never
// interpret content, thinking, tool results or response metadata as instructions.
function prepareToolTurn(result, offered, { governed = true, generation = false, taskId } = {}) {
    if (!isPlainObject(result) || (result.done !== undefined && result.done !== true)
        || result.error || Object.hasOwn(result, 'tool_calls')) {
        throw new Error('Invalid model turn');
    }
    let counter = 0;
    const calls = normalizeToolCalls(result.toolCalls, () => 'call_' + (++counter));
    const unsupported = new Set();
    for (const { function: fn } of calls) {
        const eligible = governed ? isGovernedTool(fn.name) : LOCAL_TOOL_NAMES.includes(fn.name);
        if (!eligible || !offered.has(fn.name)) {
            unsupported.add(fn.name);
        } else if (checkToolArguments(fn.name, fn.arguments, taskId).error) {
            throw new Error('Invalid tool arguments');
        }
    }
    if (unsupported.size) {
        // Generation has a bounded correction loop for invented names. Only an
        // independently granted, read-only catalog lookup may accompany one.
        const supported = calls.filter(({ function: fn }) => !unsupported.has(fn.name));
        if (!generation || !offered.size || (supported.length && (
            [...unsupported].some(name => schemas.has(name))
            || supported.some(({ function: fn }) => fn.name !== 'query_component_catalog')))) {
            return null;
        }
    }
    return calls;
}

module.exports = { normalizeToolCalls, checkToolArguments, modelToolOffer, prepareToolTurn };
