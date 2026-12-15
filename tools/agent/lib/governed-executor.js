'use strict';

const { BrokerClient } = require('./broker-client');
const {
    TOOL_TO_CAPABILITY,
    capabilityIdForTool,
    getToolDefinitions,
    getToolDescriptions,
    isGovernedTool,
} = require('./tool-registry');
const { logInfo, logWarn, logError, colorize } = require('./utils');
const { isGenerationTask, generationUnsupportedToolMessage } = require('./system-prompt');
const {
    attachArgumentNotes,
    formatArgumentError,
} = require('./tool-arguments');
const { normalizeToolCalls, checkToolArguments } = require('./native-tools');
const { MAX_RESPONSE_LENGTH } = require('./governed-response');

const BROKER_ROUTES = {
    register: '/api/v1/sessions/register',
    submit: '/api/v1/execution-requests/submit',
    heartbeat: '/api/v1/sessions/heartbeat',
    close: '/api/v1/sessions/close',
    capabilitiesList: '/api/v1/capabilities/list',
    grantsList: '/api/v1/grants/list',
    runtimeSpec: '/api/v1/runtime/spec',
    llmHealth: '/api/v1/llm/health',
    llmModels: '/api/v1/llm/models',
    llmChat: '/api/v1/llm/chat',
};

const RISK_LEVEL_LABELS = ['Low', 'Medium', 'High', 'Critical'];
const GRANT_STATUS_LABELS = ['Active', 'Expired', 'Revoked', 'Exhausted'];

// Heartbeats renew the scoped token, so they run well before the token expires:
// a third of the token's remaining lifetime, at most every five minutes and at least every ten seconds.
const HEARTBEAT_MAX_INTERVAL_MS = 5 * 60 * 1000;
const HEARTBEAT_MIN_INTERVAL_MS = 10 * 1000;

// Answers to a register request that will not change by retrying (credential rejected, task no longer
// active, role not allowed): the executor stops instead of registering again on every call.
const FINAL_REGISTRATION_STATUSES = new Set([400, 401, 403]);

// Termination reason after the kill switch invalidated the token (see isKillSwitchRejection).
const KILL_SWITCH_REASON = 'kill switch (system epoch advanced)';

class GovernedExecutor {
    // The registration secret stays in a private field: it is sent only inside the encrypted register
    // handshake and never placed in the prompt context, the system prompt or any log line.
    #registrationSecret;

    constructor(options) {
        this.brokerUrl = options.brokerUrl;
        this.brokerPubKey = options.brokerPubKey;
        this.principalId = options.principalId;
        this.taskId = options.taskId;
        this.roleId = options.roleId;
        this.#registrationSecret = options.registrationSecret || '';
        this.verbose = options.verbose || false;
        this.clientFactory = options.clientFactory || ((brokerUrl, brokerPubKey) => new BrokerClient(brokerUrl, brokerPubKey));

        this.client = null;
        this.sessionInfo = null;
        this.requestCounter = 0;
        this.toolCallCounter = 0;
        this.capabilities = [];
        this.grants = [];
        this.allowedCapabilities = [];
        this.runtimeSpec = null;
        this.promptContext = null;
        this._heartbeatTimer = null;
        this._heartbeatRunning = false;
        this._reregistration = null;
        this._terminationReason = null;
    }

    /**
     * True once the executor ended for good: the kill switch invalidated its token, or the broker refused to
     * register this principal and task again. Every later call fails at once.
     */
    get terminated() {
        return this._terminationReason !== null;
    }

    get terminationReason() {
        return this._terminationReason;
    }

    get name() {
        return 'broker-governed';
    }

    get baseUrl() {
        return this.brokerUrl;
    }

    async init() {
        this.client = this.clientFactory(this.brokerUrl, this.brokerPubKey);

        if (this.verbose) {
            logInfo(`[Governed] broker=${this.brokerUrl}`);
            logInfo(`[Governed] principal=${this.principalId} task=${this.taskId} role=${this.roleId}`);
        }

        try {
            this.sessionInfo = await this.client.registerSession(
                this.principalId,
                this.taskId,
                this.roleId,
                this.#registrationSecret
            );

            await this._loadGovernanceSnapshot();
            await this._loadRuntimeSpec();

            this.promptContext = this._buildPromptContext();

            logInfo(`[Governed] session=${this.sessionInfo.sessionId}`);
            if (this.verbose) {
                logInfo(`[Governed] session_expires_at=${this.sessionInfo.expiresAt}`);
                logInfo(`[Governed] granted_capabilities=${this.allowedCapabilities.length}`);
                if (this.runtimeSpec) {
                    logInfo(`[Governed] llm_provider=${this.runtimeSpec.provider} model=${this.resolveModel()}`);
                }
            }

            this._startHeartbeat();
            return this.sessionInfo;
        } catch (e) {
            logError(`[Governed] init failed: ${e.message}`);
            throw new Error(`Broker session init failed: ${e.message}`);
        }
    }

    async executeTool(toolName, toolArgs, context) {
        const outcome = await this.#executeToolOutcome(toolName, toolArgs, context);
        return context?.returnOutcome ? outcome : outcome.content;
    }

    // Keep the Broker decision separate from text returned by a worker.
    async #executeToolOutcome(toolName, toolArgs, context) {
        const denied = content => ({ status: 'denied', content });
        const failed = content => ({ status: 'failed', content });
        if (this.terminated) {
            return denied(`[Governed] broker session ended: ${this._terminationReason}`);
        }

        // 生成任務：名稱沒有授予時回可照做的說明（沒有這個工具、沒有工具會替它寫定義、下一步做什麼）。
        const generationTask = isGenerationTask(this.promptContext);
        const capabilityId = capabilityIdForTool(toolName);
        if (!capabilityId) {
            return denied(generationTask
                ? generationUnsupportedToolMessage(toolName, this.getAllowedToolNames())
                : `[Governed] unsupported tool: ${toolName}`);
        }

        const grantedCapabilityIds = this.getAllowedCapabilityIds();
        if (this.promptContext && grantedCapabilityIds.length === 0) {
            return denied('[Governed] session has no granted capabilities.');
        }
        if (!isGovernedTool(toolName) || !grantedCapabilityIds.includes(capabilityId)) {
            if (generationTask) {
                return denied(generationUnsupportedToolMessage(toolName, this.getAllowedToolNames()));
            }
            return denied(`[Governed] capability denied: ${capabilityId}\n` +
                `tool: ${toolName}\n` +
                `granted: ${grantedCapabilityIds.join(', ')}`);
        }

        // 宣告為 object／array 的參數以字串送達時先轉成相符的型別（生成工具另做保守的閉合修補）；
        // 仍不成功時在本地回結構化錯誤，不送 broker。
        const coerced = checkToolArguments(toolName, toolArgs, this.taskId);
        if (coerced.error) {
            logWarn(`[Governed] ${toolName}: invalid arguments (${coerced.error.code}); not sent to the broker`);
            return failed(formatArgumentError(coerced.error));
        }
        const args = coerced.args;
        if (coerced.notes.length > 0) {
            logWarn(`[Governed] ${toolName}: repaired a JSON string argument before sending`);
        }

        this.requestCounter++;
        const idempotencyKey = `${this.sessionInfo.sessionId}-${this.requestCounter}-${Date.now()}`;
        const payload = {
            route: toolName,
            args,
            project_root: context.projectRoot || '',
        };
        const intent = this._describeIntent(toolName, args);

        if (this.verbose) {
            console.error(colorize(`  [Governed] ${capabilityId} -> broker`, 'yellow'));
        }

        try {
            const result = await this._callBroker((client) => {
                // _callBroker may retry after registration with a different set of grants.
                if (!this.getAllowedCapabilityIds().includes(capabilityId)) return null;
                return client.submitRequest(capabilityId, payload, idempotencyKey, intent);
            });
            if (!result) return denied('[Governed] capability no longer granted');

            // broker 回的 execution_state 是列舉名稱（Denied、Dispatched…），比對前先轉小寫。
            const state = String(result.data?.execution_state || '').toLowerCase();
            const decision = result.data?.policy_decision;
            if (result.success !== true || state === 'denied' || state === 'pendingapproval'
                || (decision != null && decision !== 'Allow')) {
                const reason = result.data?.policy_reason || result.message || 'Request denied';
                console.error(colorize(`  [Governed] denied: ${reason}`, 'red'));
                return denied(`[Governed] request denied: ${reason}\ncapability: ${capabilityId}\ntool: ${toolName}`);
            }

            if (state === 'dispatched') {
                return failed(attachArgumentNotes(`[Governed] request dispatched (request_id: ${result.data?.request_id})`, coerced.notes));
            }
            if (state !== 'succeeded' && state !== 'failed') return failed('[Governed] invalid execution state');
            const value = result.data.result_payload ?? '[Governed] no result payload';
            const content = attachArgumentNotes(typeof value === 'string' ? value : JSON.stringify(value), coerced.notes);
            return { status: state, content };
        } catch (e) {
            logError(`[Governed] tool request failed: ${e.message}`);
            return failed(`[Governed] broker error: ${e.message}`);
        }
    }

    async healthCheck() {
        try {
            const response = await this._callBroker((client) => client.llmHealth());
            const healthy = response?.data?.healthy;
            return healthy === true;
        } catch (_) {
            return false;
        }
    }

    async listModels() {
        const response = await this._callBroker((client) => client.llmModels());
        const models = Array.isArray(response?.data) ? response.data : [];
        return models.map((model) => ({
            name: readField(model, ['name'], ''),
            size: readField(model, ['size'], null),
        })).filter((model) => model.name);
    }

    supportsToolCalling() {
        return !!this.runtimeSpec?.supportsToolCalling;
    }

    resolveModel(requestedModel) {
        if (!this.runtimeSpec) {
            return requestedModel || '';
        }
        if (this.runtimeSpec.allowModelOverride && requestedModel) {
            return requestedModel;
        }
        return this.runtimeSpec.defaultModel || requestedModel || '';
    }

    async chat(params) {
        const model = this.resolveModel(params.model);
        const payload = {
            model,
            messages: params.messages,
            tools: params.tools || [],
            stream: false,
        };

        const startTime = Date.now();
        if (params.onHeartbeat) {
            params.onHeartbeat({
                elapsed: 0,
                sinceLastToken: 0,
                status: 'thinking',
                noDataCount: 0,
                runningModels: null,
            });
        }

        const response = await this._callBroker((client) => client.llmChat(payload));
        const data = response?.data;
        if (response?.success !== true || data?.done !== true || data.error
            || (Object.hasOwn(data, 'tool_calls') && Object.hasOwn(data, 'toolCalls'))) {
            throw new Error('[Governed] incomplete or ambiguous model response rejected');
        }
        const toolCalls = normalizeToolCalls(
            readField(data, ['tool_calls', 'toolCalls'], []),
            () => `governed_call_${++this.toolCallCounter}`
        );
        let content = readField(data, ['content'], '');
        if (toolCalls.length > 0) {
            // Models often add a sentence next to their tool calls. That text is dropped here, whatever its
            // length or type: it is never parsed, executed, kept in the conversation or used as the final answer.
            if (typeof content === 'string' ? content.trim() !== '' : content !== null) {
                logWarn('[Governed] dropped assistant text returned alongside native tool calls');
            }
            content = '';
        } else {
            // A turn without tool calls is the final answer: only the short fixed JSON reply is acceptable.
            if (content === null) content = '';
            if (typeof content !== 'string' || content.length > MAX_RESPONSE_LENGTH) {
                throw new Error('[Governed] broker returned oversized or invalid assistant content; response rejected');
            }
        }
        const result = {
            content,
            toolCalls,
            thinking: readField(data, ['thinking'], ''),
            done: readField(data, ['done'], true),
            model,
            totalDuration: readField(data, ['total_duration', 'totalDuration'], 0),
            evalCount: readField(data, ['eval_count', 'evalCount'], 0),
        };

        if (params.onToken && content) {
            params.onToken(content);
        }
        if (params.onHeartbeat) {
            params.onHeartbeat({
                elapsed: Date.now() - startTime,
                sinceLastToken: 0,
                status: 'done',
            });
        }

        return result;
    }

    async close() {
        this._stopHeartbeat();
        this.allowedCapabilities = [];
        this.sessionInfo = null;

        // After the executor ended, the broker has already refused this agent; do not contact it again.
        if (this.client && this.client.sessionId && !this.terminated) {
            try {
                await this.client.closeSession('Agent session ending');
                logInfo('[Governed] session closed');
            } catch (e) {
                logWarn(`[Governed] close failed: ${e.message}`);
            }
        }
    }

    get isActive() {
        return !!(this.client && this.client.sessionId !== null);
    }

    getAllowedCapabilityIds() {
        if (this.terminated) return [];
        return this.allowedCapabilities.filter(isActiveGrant).map(item => item.capabilityId);
    }

    /** 這個 session 授予的工具名稱（與 getAllowedToolDefinitions 相同的順序）。 */
    getAllowedToolNames() {
        return this.getAllowedToolDefinitions().map((definition) => definition.function?.name).filter(Boolean);
    }

    getAllowedToolDefinitions() {
        return getToolDefinitions({ capabilityIds: this.getAllowedCapabilityIds() });
    }

    getAllowedToolDescriptions() {
        return getToolDescriptions({ capabilityIds: this.getAllowedCapabilityIds() });
    }

    getPromptContext() {
        return this.promptContext;
    }

    async _loadGovernanceSnapshot() {
        const client = this.client;
        const session = this.sessionInfo;
        const capabilitiesResponse = await client.listCapabilities();
        const grantsResponse = await client.listGrants();
        if (!session || session !== this.sessionInfo || client !== this.client) return;
        if (capabilitiesResponse?.success === false || grantsResponse?.success === false) {
            this.allowedCapabilities = [];
            throw new Error('Broker rejected governance snapshot');
        }

        this.capabilities = toArray(capabilitiesResponse)
            .map(normalizeCapability)
            .filter((capability) => capability.capabilityId);
        this.grants = toArray(grantsResponse)
            .map(normalizeGrant)
            .filter((grant) => grant.capabilityId);

        const capabilityMap = new Map(this.capabilities.map((capability) => [capability.capabilityId, capability]));
        this.allowedCapabilities = this.grants.filter(grant => {
            const capability = capabilityMap.get(grant.capabilityId);
            const scope = grant.scopeOverrideObject;
            return capability && isGovernedTool(capability.route)
                && capabilityIdForTool(capability.route) === grant.capabilityId
                && ['auto', 'auto_if_task_scope_match', 'require_approval'].includes(capability.approvalPolicy)
                && scope && typeof scope === 'object' && !Array.isArray(scope)
                && (!Object.hasOwn(scope, 'routes') || (Array.isArray(scope.routes) && scope.routes.includes(capability.route)));
        }).map((grant) => {
            const capability = capabilityMap.get(grant.capabilityId);

            return {
                capabilityId: grant.capabilityId,
                toolName: capability.route,
                route: capability.route || '',
                resourceType: capability.resourceType || '',
                approvalPolicy: capability.approvalPolicy || 'unknown',
                riskLevel: capability.riskLevel || 'Unknown',
                ttlSeconds: capability.ttlSeconds ?? null,
                paramSchema: capability.paramSchema || {},
                scopeOverride: grant.scopeOverrideObject || {},
                scopeOverrideRaw: grant.scopeOverrideRaw,
                remainingQuota: grant.remainingQuota,
                expiresAt: grant.expiresAt,
                grantStatus: grant.status,
            };
        }).filter(isActiveGrant);
    }

    async _loadRuntimeSpec() {
        const response = await this.client.getRuntimeSpec();
        const data = response?.data || {};
        this.runtimeSpec = {
            source: readField(data, ['source'], 'broker_default'),
            provider: readField(data, ['provider'], 'ollama'),
            apiFormat: readField(data, ['api_format', 'apiFormat'], 'chat'),
            defaultModel: readField(data, ['default_model', 'defaultModel'], ''),
            allowModelOverride: !!readField(data, ['allow_model_override', 'allowModelOverride'], false),
            supportsToolCalling: readField(data, ['supports_tool_calling', 'supportsToolCalling'], false) === true,
            streamingEnabled: !!readField(data, ['streaming_enabled', 'streamingEnabled'], false),
            taskId: readField(data, ['task_id', 'taskId'], ''),
            taskType: readField(data, ['task_type', 'taskType'], ''),
            assignedRoleId: readField(data, ['assigned_role_id', 'assignedRoleId'], ''),
            scopeDescriptor: readField(data, ['scope_descriptor', 'scopeDescriptor'], '{}'),
            capabilityIds: readField(data, ['capability_ids', 'capabilityIds'], []),
            llmRoutes: readField(data, ['llm_routes', 'llmRoutes'], {}),
            requestBodies: readField(data, ['request_bodies', 'requestBodies'], {}),
        };
    }

    _buildPromptContext() {
        return {
            brokerUrl: this.brokerUrl,
            brokerRoutes: {
                register: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.register),
                submit: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.submit),
                heartbeat: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.heartbeat),
                close: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.close),
                capabilitiesList: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.capabilitiesList),
                grantsList: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.grantsList),
                runtimeSpec: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.runtimeSpec),
                llmHealth: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.llmHealth),
                llmModels: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.llmModels),
                llmChat: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.llmChat),
            },
            session: {
                principalId: this.principalId,
                taskId: this.taskId,
                roleId: this.roleId,
                sessionId: this.sessionInfo?.sessionId || '',
                expiresAt: this.sessionInfo?.expiresAt || '',
            },
            runtimeSpec: this.runtimeSpec ? {
                source: this.runtimeSpec.source,
                provider: this.runtimeSpec.provider,
                apiFormat: this.runtimeSpec.apiFormat,
                defaultModel: this.runtimeSpec.defaultModel,
                resolvedModel: this.resolveModel(),
                allowModelOverride: this.runtimeSpec.allowModelOverride,
                supportsToolCalling: this.runtimeSpec.supportsToolCalling,
                streamingEnabled: this.runtimeSpec.streamingEnabled,
                taskId: this.runtimeSpec.taskId,
                taskType: this.runtimeSpec.taskType,
                assignedRoleId: this.runtimeSpec.assignedRoleId,
                scopeDescriptor: this.runtimeSpec.scopeDescriptor,
                capabilityIds: this.runtimeSpec.capabilityIds,
                llmRoutes: this.runtimeSpec.llmRoutes,
            } : null,
            allowedCapabilities: this.allowedCapabilities.map((item) => ({
                capabilityId: item.capabilityId,
                toolName: item.toolName,
                route: item.route,
                approvalPolicy: item.approvalPolicy,
                riskLevel: item.riskLevel,
                resourceType: item.resourceType,
                scopeOverride: item.scopeOverride,
                remainingQuota: item.remainingQuota,
                expiresAt: item.expiresAt,
                grantStatus: item.grantStatus,
                paramSchema: item.paramSchema,
            })),
            requestBodies: {
                registerOuter: {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.register),
                    body: {
                        v: 1,
                        client_ephemeral_pub: '<base64-spki>',
                        envelope: {
                            alg: 'ECDH-ES+A256GCM',
                            seq: 0,
                            nonce: '<base64>',
                            ciphertext: '<base64>',
                            tag: '<base64>',
                        },
                    },
                    plaintext: {
                        principal_id: this.principalId,
                        task_id: this.taskId,
                        role_id: this.roleId,
                        // Placeholder only: the prompt is sent to the model provider.
                        registration_secret: '<registration secret>',
                    },
                },
                submitOuter: {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.submit),
                    body: {
                        v: 1,
                        session_id: this.sessionInfo?.sessionId || '<session_id>',
                        envelope: {
                            alg: 'A256GCM',
                            seq: '<monotonic-sequence>',
                            nonce: '<base64>',
                            ciphertext: '<base64>',
                            tag: '<base64>',
                        },
                    },
                    plaintext: {
                        scoped_token: '<scoped token issued for this session>',
                        capability_id: this.allowedCapabilities[0]?.capabilityId || '<capability_id>',
                        intent: 'Describe the specific action requested',
                        payload: {
                            route: this.allowedCapabilities[0]?.toolName || '<route>',
                            args: this._sampleToolArgs(this.allowedCapabilities[0]),
                            project_root: '<workspace-root>',
                        },
                        idempotency_key: '<unique-request-key>',
                    },
                },
                heartbeatPlaintext: {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.heartbeat),
                    body: { scoped_token: '<scoped token issued for this session>' },
                },
                grantsListPlaintext: {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.grantsList),
                    body: { scoped_token: '<scoped token issued for this session>' },
                },
                capabilitiesListPlaintext: {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.capabilitiesList),
                    body: { scoped_token: '<scoped token issued for this session>', filter: null },
                },
                runtimeSpecPlaintext: {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.runtimeSpec),
                    body: { scoped_token: '<scoped token issued for this session>' },
                },
                llmHealthPlaintext: this.runtimeSpec?.requestBodies?.health || {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.llmHealth),
                    body: { scoped_token: '<scoped token issued for this session>' },
                },
                llmModelsPlaintext: this.runtimeSpec?.requestBodies?.models || {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.llmModels),
                    body: { scoped_token: '<scoped token issued for this session>' },
                },
                llmChatPlaintext: this.runtimeSpec?.requestBodies?.chat || {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.llmChat),
                    body: {
                        scoped_token: '<scoped token issued for this session>',
                        model: this.resolveModel(),
                        messages: [
                            { role: 'system', content: 'You are a governed agent.' },
                            { role: 'user', content: '<prompt>' },
                        ],
                        tools: [],
                        stream: false,
                    },
                },
                closePlaintext: {
                    method: 'POST',
                    url: buildRouteUrl(this.brokerUrl, BROKER_ROUTES.close),
                    body: {
                        scoped_token: '<scoped token issued for this session>',
                        reason: 'Agent session ending',
                    },
                },
            },
        };
    }

    _sampleToolArgs(capability) {
        const properties = capability?.paramSchema?.properties || {};
        const args = {};

        for (const [key, schema] of Object.entries(properties)) {
            switch (schema?.type) {
                case 'number':
                case 'integer':
                    args[key] = 0;
                    break;
                case 'boolean':
                    args[key] = false;
                    break;
                case 'array':
                    args[key] = [];
                    break;
                case 'object':
                    args[key] = {};
                    break;
                default:
                    args[key] = `<${key}>`;
                    break;
            }
        }

        return args;
    }

    _describeIntent(toolName, args) {
        switch (toolName) {
            case 'read_file':
                return `Read file: ${args.path || '(unknown)'}`;
            case 'write_file':
                return `Write file: ${args.path || '(unknown)'} (mode: ${args.mode || 'rewrite'})`;
            case 'list_directory':
                return `List directory: ${args.path || '(root)'}`;
            case 'search_files':
                return `Search files: pattern=${args.pattern || '(none)'}`;
            case 'search_content':
                return `Search content: pattern=${args.pattern || '(none)'}`;
            case 'run_command':
                return `Execute command: ${(args.command || '').substring(0, 100)}`;
            case 'apply_patch':
                return `Apply repo patch${args.base_commit ? ` (base ${String(args.base_commit).substring(0, 12)})` : ''}`;
            case 'run_build_test':
                return `Run build/test: ${(args.command || '').substring(0, 100)}`;
            case 'query_component_catalog':
                return `Query component catalog: ${String(args.section || 'overview').substring(0, 32)}` +
                    (args.name ? ` (${String(args.name).substring(0, 64)})` : '');
            case 'validate_definition':
                return 'Validate generation definition';
            case 'generate_scaffold':
                return `Generate scaffold${args.title ? `: ${String(args.title).substring(0, 120)}` : ''}`;
            default:
                return `Tool call: ${toolName}`;
        }
    }

    /**
     * Runs a broker call; when the broker rejects the session or token (HTTP 401, for example after
     * the token expired while the process was blocked), registers again once and retries the call once.
     * A rejection caused by the kill switch (system epoch advancement) ends the executor instead: it never
     * registers again, also not after its token has expired and the broker answers with a plain 401.
     */
    async _callBroker(operation) {
        if (this.terminated) {
            throw sessionEndedError(this._terminationReason);
        }

        try {
            return await operation(this.client);
        } catch (error) {
            if (isKillSwitchRejection(error)) {
                this._terminate(KILL_SWITCH_REASON);
                throw sessionEndedError(this._terminationReason);
            }
            if (!isRecoverableSessionFailure(error)) {
                throw error;
            }

            logWarn(`[Governed] broker rejected the session (${error.message}); registering again`);
            await this._reregister();
            return await operation(this.client);
        }
    }

    /**
     * Registers a new session with the same principal, task and role, then reloads grants and runtime spec.
     * A final refusal (see FINAL_REGISTRATION_STATUSES) ends the executor: the heartbeat stops and every
     * later call fails without contacting the broker. Network errors and other statuses stay retryable.
     * When the new token carries a later system epoch than the previous one, the kill switch fired in between
     * (for example while the process was suspended past its token's expiry, so it only saw an expired-token
     * 401): the new session is closed and the executor ends, as it would have on the kill switch rejection.
     */
    async _reregister() {
        if (this.terminated) {
            throw sessionEndedError(this._terminationReason);
        }

        if (!this._reregistration) {
            this._reregistration = (async () => {
                const previousEpoch = tokenEpoch(this.client?.scopedToken);
                const client = this.clientFactory(this.brokerUrl, this.brokerPubKey);
                let sessionInfo;
                try {
                    sessionInfo = await client.registerSession(
                        this.principalId,
                        this.taskId,
                        this.roleId,
                        this.#registrationSecret
                    );
                } catch (error) {
                    if (FINAL_REGISTRATION_STATUSES.has(error?.status)) {
                        this._terminate(`registering again was refused (${error.message})`);
                        throw sessionEndedError(this._terminationReason);
                    }
                    throw error;
                }
                const currentEpoch = tokenEpoch(client.scopedToken);
                if (previousEpoch !== null && currentEpoch !== null && currentEpoch > previousEpoch) {
                    try {
                        await client.closeSession('Kill switch: the agent stops');
                    } catch (_) {
                        // The session expires on its own; the executor ends either way.
                    }
                    this._terminate(KILL_SWITCH_REASON);
                    throw sessionEndedError(this._terminationReason);
                }
                this.allowedCapabilities = [];
                this.client = client;
                this.sessionInfo = sessionInfo;
                await this._loadGovernanceSnapshot();
                await this._loadRuntimeSpec();
                this.promptContext = this._buildPromptContext();
                logInfo(`[Governed] session=${this.sessionInfo.sessionId} (registered again)`);
                return sessionInfo;
            })().finally(() => {
                this._reregistration = null;
            });
        }

        return await this._reregistration;
    }

    /** Stops the executor for good (kill switch, or registering again refused): no more heartbeats, registrations or broker calls. */
    _terminate(reason) {
        if (this.terminated) {
            return;
        }
        this._terminationReason = reason;
        this._stopHeartbeat();
        logError(`[Governed] broker session ended: ${reason}`);
    }

    /**
     * One heartbeat: renews the token; on a session or token rejection registers again once.
     * A kill switch rejection ends the executor (see _callBroker).
     */
    async _heartbeatOnce() {
        if (this.terminated) {
            return false;
        }

        try {
            await this.client.heartbeat();
            // Heartbeat can extend grant expiry. Never extend a local grant on
            // the strength of the heartbeat alone; read back the actual grants.
            await this._loadGovernanceSnapshot();
            if (this.verbose) {
                logInfo('[Governed] heartbeat ok');
            }
            return true;
        } catch (e) {
            if (isKillSwitchRejection(e)) {
                this._terminate(KILL_SWITCH_REASON);
                return false;
            }
            if (!isRecoverableSessionFailure(e)) {
                logWarn(`[Governed] heartbeat failed: ${e.message}`);
                return false;
            }

            logWarn(`[Governed] heartbeat rejected (${e.message}); registering again`);
            try {
                await this._reregister();
                return true;
            } catch (registerError) {
                logWarn(`[Governed] registering again failed: ${registerError.message}`);
                return false;
            }
        }
    }

    _heartbeatIntervalMs() {
        const tokenExpiresAt = Date.parse(this.client?.tokenExpiresAt || this.sessionInfo?.tokenExpiresAt || '');
        if (!Number.isFinite(tokenExpiresAt)) {
            return HEARTBEAT_MAX_INTERVAL_MS;
        }

        const remaining = tokenExpiresAt - Date.now();
        return Math.min(HEARTBEAT_MAX_INTERVAL_MS, Math.max(HEARTBEAT_MIN_INTERVAL_MS, Math.floor(remaining / 3)));
    }

    _startHeartbeat() {
        this._stopHeartbeat();
        this._heartbeatRunning = true;

        const schedule = () => {
            if (!this._heartbeatRunning) {
                return;
            }
            this._heartbeatTimer = setTimeout(async () => {
                this._heartbeatTimer = null;
                await this._heartbeatOnce();
                schedule();
            }, this._heartbeatIntervalMs());

            if (this._heartbeatTimer.unref) {
                this._heartbeatTimer.unref();
            }
        };

        schedule();
    }

    _stopHeartbeat() {
        this._heartbeatRunning = false;
        if (this._heartbeatTimer) {
            clearTimeout(this._heartbeatTimer);
            this._heartbeatTimer = null;
        }
    }
}

/** The error every call raises once the executor has ended (it is not a session failure to recover from). */
function sessionEndedError(reason) {
    const error = new Error(`Broker session ended: ${reason}`);
    error.sessionEnded = true;
    return error;
}

/**
 * The broker refused the token because the kill switch advanced the system epoch. The executor ends:
 * a kill switch stops a running agent for good, it does not wait for the token to expire.
 */
function isKillSwitchRejection(error) {
    if (!error || error.status !== 401) {
        return false;
    }

    const message = `${error.brokerMessage || ''} ${error.message || ''}`;
    return /epoch/i.test(message);
}

/**
 * The system epoch a scoped token was issued in (its `epoch` claim), or null when the token cannot be read.
 * Only the kill switch advances the epoch, so a later epoch on a new token means the kill switch fired.
 */
function tokenEpoch(token) {
    if (typeof token !== 'string') {
        return null;
    }
    const parts = token.split('.');
    if (parts.length !== 3) {
        return null;
    }
    try {
        const payload = JSON.parse(Buffer.from(parts[1], 'base64url').toString('utf8'));
        const epoch = Number(payload.epoch);
        return Number.isInteger(epoch) ? epoch : null;
    } catch (_) {
        return null;
    }
}

/**
 * A 401 from the broker means the token or session is no longer accepted (expired, closed, revoked).
 * Registering again recovers from expiry; a kill switch rejection is handled before this check and ends the executor.
 */
function isRecoverableSessionFailure(error) {
    return !!error && error.status === 401 && !isKillSwitchRejection(error);
}

function toArray(response) {
    if (Array.isArray(response)) {
        return response;
    }
    if (Array.isArray(response?.data)) {
        return response.data;
    }
    return [];
}

function readField(source, names, fallback = null) {
    for (const name of names) {
        if (source && Object.prototype.hasOwnProperty.call(source, name) && source[name] !== undefined) {
            return source[name];
        }
    }
    return fallback;
}

function parseJson(value, fallback) {
    if (value == null || value === '') {
        return fallback;
    }
    if (typeof value === 'object') {
        return value;
    }
    try {
        return JSON.parse(value);
    } catch (_) {
        return fallback;
    }
}

function normalizeCapability(capability) {
    const capabilityId = readField(capability, ['capabilityId', 'capability_id'], '');
    const route = readField(capability, ['route'], '');
    const approvalPolicy = readField(capability, ['approvalPolicy', 'approval_policy'], 'unknown');
    const riskLevelValue = Number(readField(capability, ['riskLevelValue', 'risk_level_value'], -1));

    return {
        capabilityId,
        route,
        approvalPolicy,
        resourceType: readField(capability, ['resourceType', 'resource_type'], ''),
        ttlSeconds: readField(capability, ['ttlSeconds', 'ttl_seconds'], null),
        riskLevel: RISK_LEVEL_LABELS[riskLevelValue] || 'Unknown',
        paramSchema: parseJson(readField(capability, ['paramSchema', 'param_schema'], {}), {}),
    };
}

function normalizeGrant(grant) {
    const statusValue = readField(grant, ['statusValue', 'status_value'], -1);
    const scopeOverrideRaw = readField(grant, ['scopeOverride', 'scope_override'], '{}');

    return {
        capabilityId: readField(grant, ['capabilityId', 'capability_id'], ''),
        scopeOverrideRaw,
        scopeOverrideObject: parseJson(scopeOverrideRaw, null),
        remainingQuota: readField(grant, ['remainingQuota', 'remaining_quota'], null),
        expiresAt: readField(grant, ['expiresAt', 'expires_at'], ''),
        status: Number.isInteger(statusValue) ? GRANT_STATUS_LABELS[statusValue] || 'Unknown' : 'Unknown',
    };
}

function isActiveGrant({ grantStatus, expiresAt, remainingQuota }) {
    // Broker stores UTC; database round-trips can omit the trailing Z.
    if (typeof expiresAt !== 'string') return false;
    const utc = /(?:Z|[+-]\d\d:\d\d)$/i.test(expiresAt) ? expiresAt : expiresAt + 'Z';
    return grantStatus === 'Active' && Date.parse(utc) > Date.now()
        && Number.isInteger(remainingQuota) && (remainingQuota === -1 || remainingQuota > 0);
}

function buildRouteUrl(baseUrl, routePath) {
    return `${baseUrl.replace(/\/$/, '')}${routePath}`;
}

module.exports = { GovernedExecutor, TOOL_TO_CAPABILITY };
