using System.Text.Json;
using Broker.Helpers;
using Broker.Services;
using BrokerCore.Data;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Broker.Endpoints;

public static class LocalAdminEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        // 整個群組以 local-admin cookie 工作階段驗證（下方 endpoint filter），不使用 scoped token。
        var localAdmin = group.MapGroup("/local-admin")
            .WithBrokerAuthPolicy(BrokerAuthPolicy.LocalAdminSession);
        localAdmin.AddEndpointFilter(async (filterContext, next) =>
        {
            var ctx = filterContext.HttpContext;
            if (!TryResolveRouteAuthorization(
                    ctx.Request.Method,
                    ctx.Request.Path.Value ?? string.Empty,
                    out var permissions,
                    out var authenticatedOnly,
                    out var superAdminOnly))
            {
                return await next(filterContext);
            }

            var auth = ctx.RequestServices.GetRequiredService<LocalAdminAuthService>();
            if (authenticatedOnly)
            {
                if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                    return denied;
            }
            else if (superAdminOnly)
            {
                if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                    return denied;

                if (!string.Equals(LocalAdminRoles.Normalize(session.Role), LocalAdminRoles.SuperAdmin, StringComparison.Ordinal))
                {
                    return Results.Json(
                        ApiResponseHelper.Error("Forbidden: super_admin role required.", 403),
                        statusCode: StatusCodes.Status403Forbidden);
                }
            }
            else if (permissions.Length == 1)
            {
                if (!auth.TryRequirePermission(ctx, permissions[0], out _, out var denied))
                    return denied;
            }
            else if (permissions.Length > 1)
            {
                if (!auth.TryRequireAnyPermission(ctx, permissions, out _, out var denied))
                    return denied;
            }

            return await next(filterContext);
        });

        localAdmin.MapGet("/status", (HttpContext ctx, LocalAdminAuthService auth) =>
            Results.Ok(ApiResponseHelper.Success(auth.GetStatus(ctx))));

        localAdmin.MapPost("/login", (HttpContext ctx, LocalAdminAuthService auth) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "password", out var password, out var error))
                return error!;

            var newPassword = body.TryGetProperty("new_password", out var np) && np.ValueKind == JsonValueKind.String
                ? np.GetString()
                : null;
            var username = body.TryGetProperty("username", out var un) && un.ValueKind == JsonValueKind.String
                ? un.GetString()
                : "admin";

            try
            {
                var result = auth.Login(ctx, username ?? "admin", password, newPassword);
                return Results.Ok(ApiResponseHelper.Success(result));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponseHelper.Error(ex.Message));
            }
        });

        localAdmin.MapPost("/change-password", (HttpContext ctx, LocalAdminAuthService auth) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "current_password", out var currentPassword, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "new_password", out var newPassword, out error))
                return error!;

            try
            {
                var result = auth.ChangePassword(ctx, currentPassword, newPassword);
                return Results.Ok(ApiResponseHelper.Success(result));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponseHelper.Error(ex.Message));
            }
        });

        localAdmin.MapPost("/logout", (HttpContext ctx, LocalAdminAuthService auth) =>
        {
            auth.Logout(ctx);
            return Results.Ok(ApiResponseHelper.Success(new { ok = true }));
        });

        localAdmin.MapGet("/operators", (HttpContext ctx, LocalAdminAuthService auth) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var items = auth.ListOperators();
            return Results.Ok(ApiResponseHelper.Success(new { total = items.Count, items }));
        });

        localAdmin.MapPost("/operators", (HttpContext ctx, LocalAdminAuthService auth) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                return denied;

            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "username", out var username, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "role", out var role, out error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "password", out var password, out error))
                return error!;

            var displayName = GetString(body, "display_name", username);
            try
            {
                var item = auth.CreateOperator(username, displayName, role, password, session.OperatorId);
                return Results.Ok(ApiResponseHelper.Success(new { item }));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponseHelper.Error(ex.Message));
            }
        });

        localAdmin.MapPost("/operators/{operatorId}/role", (HttpContext ctx, LocalAdminAuthService auth, string operatorId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                return denied;

            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "role", out var role, out var error))
                return error!;

            try
            {
                var item = auth.UpdateOperatorRole(Uri.UnescapeDataString(operatorId), role, session.OperatorId);
                return Results.Ok(ApiResponseHelper.Success(new { item }));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponseHelper.Error(ex.Message));
            }
        });

        localAdmin.MapPost("/operators/{operatorId}/disable", (HttpContext ctx, LocalAdminAuthService auth, string operatorId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                return denied;

            try
            {
                var item = auth.DisableOperator(Uri.UnescapeDataString(operatorId), session.OperatorId);
                return Results.Ok(ApiResponseHelper.Success(new { item }));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponseHelper.Error(ex.Message));
            }
        });

        localAdmin.MapPost("/operators/{operatorId}/reset-password", (HttpContext ctx, LocalAdminAuthService auth, string operatorId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                return denied;

            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "password", out var password, out var error))
                return error!;

            try
            {
                var item = auth.ResetOperatorPassword(Uri.UnescapeDataString(operatorId), password, session.OperatorId);
                return Results.Ok(ApiResponseHelper.Success(new { item }));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponseHelper.Error(ex.Message));
            }
        });

        localAdmin.MapPost("/operators/{operatorId}/revoke-sessions", (HttpContext ctx, LocalAdminAuthService auth, string operatorId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                return denied;

            var revoked = auth.RevokeOperatorSessions(Uri.UnescapeDataString(operatorId), session.OperatorId);
            return Results.Ok(ApiResponseHelper.Success(new { revoked }));
        });

        localAdmin.MapGet("/system/status", (HttpContext ctx, LocalAdminAuthService auth, BrokerDb db, ILlmProxyService llm, EmbeddingService embedding, LlmProxyOptions llmOptions, RagPipelineService rag) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            bool llmOk = false;
            string llmError = string.Empty;
            try { llmOk = llm.HealthCheckAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { llmError = ex.Message; }

            var articleCount = db.GetAll<BrokerCore.Models.SharedContextEntry>().Count;
            var vectorCount = db.GetAll<BrokerCore.Models.VectorEntry>().Count;
            var convCount = db.Query<int>("SELECT COUNT(DISTINCT key) FROM shared_context_entries WHERE key LIKE 'convlog:%'").FirstOrDefault();

            return Results.Ok(ApiResponseHelper.Success(new
            {
                status = llmOk ? "ok" : "degraded",
                timestamp = DateTime.UtcNow,
                services = new
                {
                    llm = new { ok = llmOk, error = llmError, model = llmOptions.DefaultModel, provider = llmOptions.Provider },
                    embedding = new { ok = embedding.IsEnabled, model = embedding.ModelName },
                    rag_pipeline = new { query_rewrite = rag.QueryRewriteEnabled, rerank = rag.RerankEnabled, cache = rag.CacheEnabled }
                },
                database = new
                {
                    shared_context_entries = articleCount,
                    vector_entries = vectorCount,
                    active_conversations = convCount
                }
            }));
        });

        localAdmin.MapGet("/line/users", (HttpContext ctx, LocalAdminAuthService auth, HighLevelCoordinator coordinator) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var users = coordinator.ListLineUsers();
            return Results.Ok(ApiResponseHelper.Success(new { total = users.Count, users }));
        });

        localAdmin.MapGet("/workflow/summary", (HttpContext ctx, LocalAdminAuthService auth, HighLevelWorkflowAdminService workflow) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var limitValue = ctx.Request.Query["limit"].ToString();
            var limit = int.TryParse(limitValue, out var parsedLimit) ? parsedLimit : 20;
            return Results.Ok(ApiResponseHelper.Success(workflow.GetSnapshot(limit)));
        });

        localAdmin.MapGet("/workflow/execution-intents/{documentId}", (HttpContext ctx, LocalAdminAuthService auth, HighLevelWorkflowAdminService workflow, string documentId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var item = workflow.ReadExecutionIntent(Uri.UnescapeDataString(documentId));
            return item == null
                ? Results.NotFound(ApiResponseHelper.Error("Execution intent not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item }));
        });

        localAdmin.MapGet("/workflow/handoffs/{documentId}", (HttpContext ctx, LocalAdminAuthService auth, HighLevelWorkflowAdminService workflow, string documentId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var item = workflow.ReadHandoff(Uri.UnescapeDataString(documentId));
            return item == null
                ? Results.NotFound(ApiResponseHelper.Error("Handoff not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item }));
        });

        localAdmin.MapGet("/atomic-task-chains", (
            HttpContext ctx,
            LocalAdminAuthService auth,
            IAtomicTaskChainStore store,
            int limit = 50,
            string? state = null,
            string? task_id = null,
            string? plan_id = null) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            if (!AtomicTaskChainEndpoints.TryParseState(state, out var parsedState, out var error))
                return Results.BadRequest(ApiResponseHelper.Error(error!));

            return Results.Ok(ApiResponseHelper.Success(AtomicTaskChainEndpoints.BuildListPayload(
                store,
                limit,
                parsedState,
                task_id,
                plan_id)));
        });

        localAdmin.MapGet("/atomic-task-chains/{chainId}", (HttpContext ctx, LocalAdminAuthService auth, IAtomicTaskChainStore store, string chainId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var detail = AtomicTaskChainEndpoints.BuildDetailPayload(store, Uri.UnescapeDataString(chainId));
            return detail is null
                ? Results.NotFound(ApiResponseHelper.Error("Atomic task chain not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(detail));
        });

        localAdmin.MapGet("/line/conversations", (HttpContext ctx, LocalAdminAuthService auth, LineChatGateway gateway) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var conversations = gateway.ListConversations();
            return Results.Ok(ApiResponseHelper.Success(new { total = conversations.Count, conversations }));
        });

        localAdmin.MapGet("/line/conversations/{userId}", (HttpContext ctx, LocalAdminAuthService auth, LineChatGateway gateway, string userId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var messages = gateway.GetConversation(userId);
            return Results.Ok(ApiResponseHelper.Success(new { user_id = userId, total = messages.Count, messages }));
        });

        localAdmin.MapDelete("/line/conversations/{userId}", (HttpContext ctx, LocalAdminAuthService auth, LineChatGateway gateway, string userId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            gateway.ClearConversation(userId);
            return Results.Ok(ApiResponseHelper.Success(new { ok = true }));
        });

        localAdmin.MapPost("/line/chat", async (HttpContext ctx, LocalAdminAuthService auth, LineChatGateway gateway) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "user_id", out var userId, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "message", out var message, out error))
                return error!;
            var result = await gateway.ChatAsync(userId, message, ctx.RequestAborted);
            return Results.Ok(ApiResponseHelper.Success(new
            {
                reply = result.Reply,
                error = result.Error,
                rag_snippets = result.RagSnippets,
                history_count = result.HistoryCount
            }));
        });

        localAdmin.MapPost("/web-report", async (HttpContext ctx, LocalAdminAuthService auth, Broker.Services.WebReportSynthesisService reports) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "topic", out var topic, out var error))
                return error!;

            var userId = body.TryGetProperty("user_id", out var userNode) ? userNode.GetString() : null;
            var maxSources = body.TryGetProperty("max_sources", out var maxNode) && maxNode.TryGetInt32(out var ms) ? ms : 5;

            if (string.IsNullOrWhiteSpace(userId))
            {
                var preview = await reports.GenerateReportAsync(topic, maxSources, ct: ctx.RequestAborted);
                return Results.Ok(ApiResponseHelper.Success(new
                {
                    topic = preview.Topic,
                    file_name = preview.FileName,
                    llm_succeeded = preview.LlmSucceeded,
                    markdown = preview.Markdown,
                    sources = preview.Sources.Select(s => new { s.Title, s.Url }),
                    delivered = false
                }));
            }

            var (report, delivery) = await reports.GenerateAndDeliverAsync(userId, topic, maxSources, ctx.RequestAborted);
            return Results.Ok(ApiResponseHelper.Success(new
            {
                topic = report.Topic,
                file_name = report.FileName,
                llm_succeeded = report.LlmSucceeded,
                markdown = report.Markdown,
                sources = report.Sources.Select(s => new { s.Title, s.Url }),
                delivered = delivery?.Success ?? false,
                delivery_status = delivery?.OverallStatus
            }));
        });

        localAdmin.MapGet("/line/registration-policy", (HttpContext ctx, LocalAdminAuthService auth, HighLevelCoordinator coordinator) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            return Results.Ok(ApiResponseHelper.Success(new { policy = coordinator.GetLineAnonymousRegistrationPolicy() }));
        });

        localAdmin.MapPost("/line/registration-policy", (HttpContext ctx, LocalAdminAuthService auth, HighLevelCoordinator coordinator) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "policy", out var policy, out var error))
                return error!;
            return Results.Ok(ApiResponseHelper.Success(new { policy = coordinator.SetLineAnonymousRegistrationPolicy(policy) }));
        });

        localAdmin.MapPost("/line/users/permissions", (HttpContext ctx, LocalAdminAuthService auth, HighLevelCoordinator coordinator) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "user_id", out var userId, out var error))
                return error!;

            static bool? ReadBoolean(JsonElement body, string name)
            {
                if (!body.TryGetProperty(name, out var prop))
                    return null;
                return prop.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
            }

            var updated = coordinator.SetLineUserPermissions(userId, new HighLevelUserPermissionsPatch
            {
                AllowQuery = ReadBoolean(body, "allow_query"),
                AllowTransport = ReadBoolean(body, "allow_transport"),
                AllowProduction = ReadBoolean(body, "allow_production"),
                AllowBrowserDelegated = ReadBoolean(body, "allow_browser_delegated"),
                AllowDeployment = ReadBoolean(body, "allow_deployment")
            });

            return updated == null
                ? Results.NotFound(ApiResponseHelper.Error("Profile not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(updated));
        });

        localAdmin.MapPost("/line/users/registration/review", (HttpContext ctx, LocalAdminAuthService auth, HighLevelCoordinator coordinator) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequiredFields(body, new[] { "user_id", "action" }, out var values, out var error))
                return error!;
            var note = body.TryGetProperty("note", out var noteProp) && noteProp.ValueKind == JsonValueKind.String ? noteProp.GetString() : null;
            var reviewed = coordinator.ReviewLineUserRegistration(values["user_id"], values["action"], note);
            return reviewed == null
                ? Results.NotFound(ApiResponseHelper.Error("Profile not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(reviewed));
        });

        localAdmin.MapGet("/browser/site-bindings", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var identityMode = ctx.Request.Query["identity_mode"].ToString();
            var principalId = ctx.Request.Query["principal_id"].ToString();
            return Results.Ok(ApiResponseHelper.Success(new
            {
                items = service.ListSiteBindings(string.IsNullOrWhiteSpace(identityMode) ? null : identityMode, string.IsNullOrWhiteSpace(principalId) ? null : principalId)
            }));
        });

        localAdmin.MapPost("/browser/site-bindings", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "display_name", out var displayName, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "identity_mode", out var identityMode, out error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "site_class", out var siteClass, out error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "origin", out var origin, out error))
                return error!;
            var binding = new BrokerCore.Models.BrowserSiteBinding
            {
                SiteBindingId = GetString(body, "site_binding_id"),
                DisplayName = displayName,
                IdentityMode = identityMode,
                SiteClass = siteClass,
                Origin = origin,
                PrincipalId = GetOptionalString(body, "principal_id"),
                Status = GetString(body, "status", "active"),
                MetadataJson = GetRawJson(body, "metadata_json", "{}")
            };
            return Results.Ok(ApiResponseHelper.Success(new { item = service.UpsertSiteBinding(binding) }));
        });

        localAdmin.MapGet("/browser/user-grants", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var principalId = ctx.Request.Query["principal_id"].ToString();
            return Results.Ok(ApiResponseHelper.Success(new { items = service.ListUserGrants(string.IsNullOrWhiteSpace(principalId) ? null : principalId) }));
        });

        localAdmin.MapPost("/browser/user-grants", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "principal_id", out var principalId, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "consent_ref", out var consentRef, out error))
                return error!;
            var grant = new BrokerCore.Models.BrowserUserGrant
            {
                UserGrantId = GetString(body, "user_grant_id"),
                PrincipalId = principalId,
                SiteBindingId = GetOptionalString(body, "site_binding_id"),
                Status = GetString(body, "status", "active"),
                ConsentRef = consentRef,
                ScopesJson = GetRawJson(body, "scopes_json", "{}"),
                ExpiresAt = TryGetDateTime(body, "expires_at")
            };
            return Results.Ok(ApiResponseHelper.Success(new { item = service.UpsertUserGrant(grant) }));
        });

        localAdmin.MapGet("/browser/system-bindings", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            return Results.Ok(ApiResponseHelper.Success(new { items = service.ListSystemBindings() }));
        });

        localAdmin.MapPost("/browser/system-bindings", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "display_name", out var displayName, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "secret_ref", out var secretRef, out error))
                return error!;
            var binding = new BrokerCore.Models.BrowserSystemBinding
            {
                SystemBindingId = GetString(body, "system_binding_id"),
                DisplayName = displayName,
                SiteBindingId = GetOptionalString(body, "site_binding_id"),
                Status = GetString(body, "status", "active"),
                SecretRef = secretRef
            };
            return Results.Ok(ApiResponseHelper.Success(new { item = service.UpsertSystemBinding(binding) }));
        });

        localAdmin.MapGet("/browser/leases", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var principalId = ctx.Request.Query["principal_id"].ToString();
            return Results.Ok(ApiResponseHelper.Success(new { items = service.ListSessionLeases(string.IsNullOrWhiteSpace(principalId) ? null : principalId) }));
        });

        localAdmin.MapPost("/browser/leases/issue", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "tool_id", out var toolId, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "principal_id", out var principalId, out error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "identity_mode", out var identityMode, out error))
                return error!;
            var expiresAt = TryGetDateTime(body, "expires_at") ?? DateTime.UtcNow.AddMinutes(30);
            var lease = service.IssueSessionLease(toolId, principalId, identityMode, expiresAt, GetOptionalString(body, "site_binding_id"));
            return Results.Ok(ApiResponseHelper.Success(new { item = lease }));
        });

        localAdmin.MapPost("/browser/leases/revoke", (HttpContext ctx, LocalAdminAuthService auth, BrowserBindingService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "session_lease_id", out var leaseId, out var error))
                return error!;
            var lease = service.RevokeSessionLease(leaseId);
            return lease == null
                ? Results.NotFound(ApiResponseHelper.Error("Session lease not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item = lease }));
        });

        localAdmin.MapPost("/browser/requests/build", (HttpContext ctx, LocalAdminAuthService auth, IBrowserExecutionRequestBuilder builder) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequiredFields(body,
                    new[] { "tool_id", "capability_id", "route", "principal_id", "task_id", "session_id", "start_url", "intended_action_level" },
                    out var values,
                    out var error))
            {
                return error!;
            }

            var input = BuildBrowserRequestBuildInput(body, values);
            var result = builder.TryBuild(values["tool_id"], input);
            return !result.Success
                ? Results.BadRequest(ApiResponseHelper.Error(result.Error ?? "browser_request_build_failed"))
                : Results.Ok(ApiResponseHelper.Success(new { request = result.Request }));
        });

        localAdmin.MapPost("/browser/execute", async (HttpContext ctx, LocalAdminAuthService auth, BrowserExecutionRuntimeService runtimeService, CancellationToken cancellationToken) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequiredFields(body,
                    new[] { "tool_id", "capability_id", "route", "principal_id", "task_id", "session_id", "start_url", "intended_action_level" },
                    out var values,
                    out var error))
            {
                return error!;
            }

            var input = BuildBrowserRequestBuildInput(body, values);
            var result = await runtimeService.ExecuteAnonymousReadAsync(values["tool_id"], input, cancellationToken);
            return !result.Success
                ? Results.BadRequest(ApiResponseHelper.Error(result.Error ?? "browser_execution_failed"))
                : Results.Ok(ApiResponseHelper.Success(new
                {
                    request = result.Request,
                    result = result.Result
                }));
        });

        localAdmin.MapGet("/browser/executions", (HttpContext ctx, LocalAdminAuthService auth, BrowserExecutionRuntimeService runtimeService) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var principalId = ctx.Request.Query["principal_id"].ToString();
            var limitValue = ctx.Request.Query["limit"].ToString();
            var limit = int.TryParse(limitValue, out var parsedLimit) ? parsedLimit : 20;
            return Results.Ok(ApiResponseHelper.Success(new
            {
                items = runtimeService.ListRecentExecutions(limit, string.IsNullOrWhiteSpace(principalId) ? null : principalId)
            }));
        });

        localAdmin.MapGet("/browser/executions/{documentId}", (HttpContext ctx, LocalAdminAuthService auth, BrowserExecutionRuntimeService runtimeService, string documentId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var decoded = Uri.UnescapeDataString(documentId);
            var item = runtimeService.ReadExecution(decoded);
            return item == null
                ? Results.NotFound(ApiResponseHelper.Error("Browser execution evidence not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item }));
        });

        localAdmin.MapGet("/deployment/targets", (HttpContext ctx, LocalAdminAuthService auth, AzureIisDeploymentTargetService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var status = ctx.Request.Query["status"].ToString();
            return Results.Ok(ApiResponseHelper.Success(new { items = service.ListTargets(string.IsNullOrWhiteSpace(status) ? null : status) }));
        });

        localAdmin.MapPost("/deployment/targets", (HttpContext ctx, LocalAdminAuthService auth, AzureIisDeploymentTargetService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "display_name", out var displayName, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "vm_host", out var vmHost, out error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "site_name", out var siteName, out error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "app_pool_name", out var appPoolName, out error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "physical_path", out var physicalPath, out error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "secret_ref", out var secretRef, out error))
                return error!;
            var target = new BrokerCore.Models.AzureIisDeploymentTarget
            {
                TargetId = GetString(body, "target_id"),
                DisplayName = displayName,
                Provider = GetString(body, "provider", "azure_vm_iis"),
                VmHost = vmHost,
                Port = GetInt(body, "port", 5985),
                UseSsl = GetBool(body, "use_ssl", false),
                Transport = GetString(body, "transport", "winrm_powershell"),
                SiteName = siteName,
                DeploymentMode = GetString(body, "deployment_mode", "site_root"),
                ApplicationPath = GetString(body, "application_path", string.Empty),
                AppPoolName = appPoolName,
                PhysicalPath = physicalPath,
                HealthCheckPath = GetString(body, "health_check_path", string.Empty),
                HealthCheckBaseUrl = GetString(body, "health_check_base_url", string.Empty),
                SecretRef = secretRef,
                Status = GetString(body, "status", "active"),
                MetadataJson = GetRawJson(body, "metadata_json", "{}")
            };
            try
            {
                return Results.Ok(ApiResponseHelper.Success(new { item = service.UpsertTarget(target) }));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponseHelper.Error(ex.Message));
            }
        });

        localAdmin.MapPost("/deployment/preview", (HttpContext ctx, LocalAdminAuthService auth, AzureIisDeploymentPreviewService previewService) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "target_id", out var targetId, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "project_path", out var projectPath, out error))
                return error!;
            var input = BuildDeploymentInput(body, targetId, projectPath);
            var result = previewService.Preview("deploy.azure-vm-iis", input);
            return !result.Success
                ? Results.BadRequest(ApiResponseHelper.Error(result.Error ?? "deployment_preview_failed"))
                : Results.Ok(ApiResponseHelper.Success(new { request = result.Request, result = result.Result }));
        });

        localAdmin.MapPost("/deployment/execute", async (HttpContext ctx, LocalAdminAuthService auth, AzureIisDeploymentExecutionService executionService, CancellationToken cancellationToken) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "target_id", out var targetId, out var error))
                return error!;
            if (!RequestBodyHelper.TryGetRequired(body, "project_path", out var projectPath, out error))
                return error!;
            var input = BuildDeploymentInput(body, targetId, projectPath);
            var dryRun = GetBool(body, "dry_run", false);
            var result = await executionService.ExecuteAsync("deploy.azure-vm-iis", input, dryRun, cancellationToken);
            return !result.Success
                ? Results.BadRequest(ApiResponseHelper.Error(result.Result?.Message ?? result.Error ?? "deployment_execute_failed"))
                : Results.Ok(ApiResponseHelper.Success(new { request = result.Request, result = result.Result }));
        });

        localAdmin.MapGet("/deployment/executions", (HttpContext ctx, LocalAdminAuthService auth, AzureIisDeploymentExecutionService executionService) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var targetId = ctx.Request.Query["target_id"].ToString();
            var limitValue = ctx.Request.Query["limit"].ToString();
            var limit = int.TryParse(limitValue, out var parsedLimit) ? parsedLimit : 20;
            return Results.Ok(ApiResponseHelper.Success(new
            {
                items = executionService.ListRecentExecutions(limit, string.IsNullOrWhiteSpace(targetId) ? null : targetId)
            }));
        });

        localAdmin.MapGet("/deployment/executions/{documentId}", (HttpContext ctx, LocalAdminAuthService auth, AzureIisDeploymentExecutionService executionService, string documentId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var decoded = Uri.UnescapeDataString(documentId);
            var item = executionService.ReadExecution(decoded);
            return item == null
                ? Results.NotFound(ApiResponseHelper.Error("Deployment execution evidence not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item }));
        });

        localAdmin.MapGet("/delivery/google-drive/status", (HttpContext ctx, LocalAdminAuthService auth, GoogleDriveShareService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            return Results.Ok(ApiResponseHelper.Success(service.GetStatus()));
        });

        localAdmin.MapGet("/delivery/google-drive/oauth/status", (HttpContext ctx, LocalAdminAuthService auth, GoogleDriveOAuthService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            return Results.Ok(ApiResponseHelper.Success(service.GetStatus()));
        });

        localAdmin.MapGet("/delivery/google-drive/oauth/credentials", (HttpContext ctx, LocalAdminAuthService auth, GoogleDriveOAuthService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            return Results.Ok(ApiResponseHelper.Success(new { items = service.ListCredentials() }));
        });

        localAdmin.MapPost("/delivery/google-drive/oauth/start", (HttpContext ctx, LocalAdminAuthService auth, GoogleDriveOAuthService service) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "user_id", out var userId, out var error))
                return error!;
            var channel = GetString(body, "channel", "line");
            var result = service.StartAuthorization(channel, userId);
            return Results.Ok(ApiResponseHelper.Success(result));
        });

        localAdmin.MapPost("/delivery/google-drive/share", async (HttpContext ctx, LocalAdminAuthService auth, GoogleDriveShareService service, CancellationToken cancellationToken) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "file_path", out var filePath, out var error))
                return error!;

            var result = await service.ShareFileAsync(new GoogleDriveShareRequest
            {
                FilePath = filePath,
                FileName = GetString(body, "file_name", string.Empty),
                FolderId = GetString(body, "folder_id", string.Empty),
                ShareMode = GetString(body, "share_mode", string.Empty),
                IdentityMode = GetString(body, "identity_mode", string.Empty),
                Channel = GetString(body, "channel", "line"),
                UserId = GetString(body, "user_id", string.Empty)
            }, cancellationToken);

            return result.Success
                ? Results.Ok(ApiResponseHelper.Success(result))
                : Results.BadRequest(ApiResponseHelper.Error(result.Message));
        });

        localAdmin.MapPost("/line/users/artifacts/deliver", async (HttpContext ctx, LocalAdminAuthService auth, LineArtifactDeliveryService service, CancellationToken cancellationToken) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "user_id", out var userId, out var error))
                return error!;

            var result = await service.GenerateAndDeliverAsync(new LineArtifactDeliveryRequest
            {
                UserId = userId,
                FileName = GetString(body, "file_name", string.Empty),
                Format = GetString(body, "format", string.Empty),
                Content = GetString(body, "content", string.Empty),
                UploadToGoogleDrive = GetBool(body, "upload_to_google_drive", true),
                IdentityMode = GetString(body, "identity_mode", string.Empty),
                FolderId = GetString(body, "folder_id", string.Empty),
                ShareMode = GetString(body, "share_mode", "anyone_with_link"),
                SendLineNotification = GetBool(body, "send_line_notification", true),
                NotificationTitle = GetString(body, "notification_title", string.Empty)
            }, cancellationToken);

            return result.Success
                ? Results.Ok(ApiResponseHelper.Success(result))
                : Results.BadRequest(ApiResponseHelper.Error(result.Message));
        });

        localAdmin.MapGet("/line/users/{userId}/artifacts", (HttpContext ctx, LocalAdminAuthService auth, HighLevelLineWorkspaceService workspaceService, string userId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var limitValue = ctx.Request.Query["limit"].ToString();
            var limit = int.TryParse(limitValue, out var parsedLimit) ? parsedLimit : 50;
            var items = workspaceService.ListArtifacts(userId, limit);
            return Results.Ok(ApiResponseHelper.Success(new { user_id = userId, total = items.Count, items }));
        });

        localAdmin.MapGet("/line/artifacts/{documentId}", (HttpContext ctx, LocalAdminAuthService auth, HighLevelLineWorkspaceService workspaceService, string documentId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var item = workspaceService.ReadArtifact(Uri.UnescapeDataString(documentId));
            return item == null
                ? Results.NotFound(ApiResponseHelper.Error("Artifact not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item }));
        });

        // --- Observation alerts ---

        localAdmin.MapGet("/alerts", (HttpContext ctx, LocalAdminAuthService auth, IObservationService observationService) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var hoursBack = int.TryParse(ctx.Request.Query["hours"].ToString(), out var h) ? h : 24;
            var limitValue = ctx.Request.Query["limit"].ToString();
            var limit = int.TryParse(limitValue, out var pl) ? pl : 50;

            var since = DateTime.UtcNow.AddHours(-hoursBack);
            var alerts = observationService.GetAlerts(since, ObservationSeverity.Warning, limit);
            return Results.Ok(ApiResponseHelper.Success(new { since, total = alerts.Count, items = alerts }));
        });

        // --- Artifact delivery management ---

        localAdmin.MapGet("/line/artifacts", (HttpContext ctx, LocalAdminAuthService auth, HighLevelLineWorkspaceService workspaceService) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var status = ctx.Request.Query["status"].ToString();
            var limitValue = ctx.Request.Query["limit"].ToString();
            var offsetValue = ctx.Request.Query["offset"].ToString();
            var limit = int.TryParse(limitValue, out var pl) ? pl : 50;
            var offset = int.TryParse(offsetValue, out var po) ? po : 0;

            var items = workspaceService.ListAllArtifacts(
                string.IsNullOrWhiteSpace(status) ? null : status, limit, offset);

            return Results.Ok(ApiResponseHelper.Success(new { total = items.Count, items }));
        });

        localAdmin.MapPost("/line/artifacts/{artifactId}/retry-drive", async (HttpContext ctx, LocalAdminAuthService auth, LineArtifactDeliveryService service, string artifactId, CancellationToken cancellationToken) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var result = await service.RetryDriveUploadAsync(artifactId, cancellationToken);
            return result.Success
                ? Results.Ok(ApiResponseHelper.Success(result))
                : Results.BadRequest(ApiResponseHelper.Error(result.Message));
        });

        localAdmin.MapPost("/line/notifications/{notificationId}/retry", (HttpContext ctx, LocalAdminAuthService auth, HighLevelLineWorkspaceService workspaceService, string notificationId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;

            var ok = workspaceService.ResetNotificationToPending(notificationId);
            return ok
                ? Results.Ok(ApiResponseHelper.Success(new { notification_id = notificationId, status = "pending" }))
                : Results.NotFound(ApiResponseHelper.Error("Notification not found or could not be reset.", 404));
        });

        localAdmin.MapGet("/tool-specs", (HttpContext ctx, LocalAdminAuthService auth, IToolSpecRegistry registry) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var filter = ctx.Request.Query["filter"].ToString();
            return Results.Ok(ApiResponseHelper.Success(new { items = registry.List(string.IsNullOrWhiteSpace(filter) ? null : filter) }));
        });

        localAdmin.MapPost("/tool-specs/get", (HttpContext ctx, LocalAdminAuthService auth, IToolSpecRegistry registry) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out _, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "tool_id", out var toolId, out var error))
                return error!;
            var spec = registry.Get(toolId);
            return spec == null
                ? Results.NotFound(ApiResponseHelper.Error("Tool spec not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item = spec }));
        });

        // ── §18.2-C2 審批(管理員,全域;localhost-only 後台)──
        localAdmin.MapGet("/approvals", (HttpContext ctx, LocalAdminAuthService auth, IBrokerService broker) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                return denied;
            var items = broker.ListPendingApprovalDetailsForApprover(BuildLocalAdminApproverId(session), isAdmin: true);
            return Results.Ok(ApiResponseHelper.Success(new { total = items.Count, items }));
        });

        localAdmin.MapPost("/approvals/{approvalId}/approve", async (HttpContext ctx, LocalAdminAuthService auth, IBrokerService broker, string approvalId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            var reason = body.TryGetProperty("reason", out var r) ? r.GetString() ?? string.Empty : string.Empty;
            var result = await broker.ApproveExecutionAsync(approvalId, BuildLocalAdminApproverId(session), reason, isAdmin: true);
            return result == null
                ? Results.NotFound(ApiResponseHelper.Error("Approval not found or already decided.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item = result }));
        });

        localAdmin.MapPost("/approvals/{approvalId}/reject", (HttpContext ctx, LocalAdminAuthService auth, IBrokerService broker, string approvalId) =>
        {
            if (!auth.TryRequireAuthenticated(ctx, out var session, out var denied))
                return denied;
            var body = RequestBodyHelper.GetBody(ctx);
            var reason = body.TryGetProperty("reason", out var r) ? r.GetString() ?? string.Empty : string.Empty;
            var result = broker.RejectExecution(approvalId, BuildLocalAdminApproverId(session), reason, isAdmin: true);
            return result == null
                ? Results.NotFound(ApiResponseHelper.Error("Approval not found or already decided.", 404))
                : Results.Ok(ApiResponseHelper.Success(new { item = result }));
        });
    }

    private static bool TryResolveRouteAuthorization(
        string method,
        string path,
        out string[] permissions,
        out bool authenticatedOnly,
        out bool superAdminOnly)
    {
        permissions = Array.Empty<string>();
        authenticatedOnly = false;
        superAdminOnly = false;

        var localPath = NormalizeLocalAdminPath(path);
        if (localPath is "/status" or "/login")
            return false;

        if (localPath is "/logout" or "/change-password")
        {
            authenticatedOnly = true;
            return true;
        }

        if (localPath.StartsWith("/operators", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.PermissionOperatorManage, out permissions);

        if (localPath.Equals("/system/status", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.SystemStatusRead, out permissions);

        if (localPath.StartsWith("/workflow", StringComparison.OrdinalIgnoreCase))
            return RequireAny(out permissions, LocalAdminPermissions.SystemStatusRead, LocalAdminPermissions.AuditRead);

        if (localPath.StartsWith("/atomic-task-chains", StringComparison.OrdinalIgnoreCase))
            return RequireAny(out permissions, LocalAdminPermissions.SystemMonitorRead, LocalAdminPermissions.AuditRead);

        if (localPath.StartsWith("/line/users/artifacts/deliver", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.SystemDeliveryManage, out permissions);

        if (localPath.StartsWith("/line/users/", StringComparison.OrdinalIgnoreCase) &&
            localPath.Contains("/artifacts", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase)
                ? RequireAny(out permissions, LocalAdminPermissions.PermissionUserManage, LocalAdminPermissions.AuditRead)
                : Require(LocalAdminPermissions.SystemDeliveryManage, out permissions);
        }

        if (localPath.Equals("/line/users", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase))
        {
            return RequireAny(out permissions, LocalAdminPermissions.PermissionUserManage, LocalAdminPermissions.AuditRead);
        }

        if (localPath.StartsWith("/line/users/permissions", StringComparison.OrdinalIgnoreCase) ||
            localPath.StartsWith("/line/users/registration/review", StringComparison.OrdinalIgnoreCase))
        {
            return Require(LocalAdminPermissions.PermissionUserManage, out permissions);
        }

        if (localPath.StartsWith("/line/conversations", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase)
                ? RequireAny(out permissions, LocalAdminPermissions.PermissionUserManage, LocalAdminPermissions.AuditRead)
                : Require(LocalAdminPermissions.PermissionUserManage, out permissions);
        }

        if (localPath.StartsWith("/line/chat", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.PermissionUserManage, out permissions);

        if (localPath.Equals("/line/registration-policy", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase)
                ? RequireAny(out permissions, LocalAdminPermissions.PermissionRegistrationManage, LocalAdminPermissions.AuditRead)
                : Require(LocalAdminPermissions.PermissionRegistrationManage, out permissions);
        }

        if (localPath.StartsWith("/line/artifacts", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase)
                ? RequireAny(out permissions, LocalAdminPermissions.SystemDeliveryManage, LocalAdminPermissions.AuditRead)
                : Require(LocalAdminPermissions.SystemDeliveryManage, out permissions);
        }

        if (localPath.StartsWith("/line/notifications", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.SystemDeliveryManage, out permissions);

        if (localPath.StartsWith("/web-report", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.SystemDeliveryManage, out permissions);

        if (localPath.StartsWith("/browser/user-grants", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.PermissionBrowserGrantManage, out permissions);

        if (localPath.StartsWith("/browser", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.SystemBrowserManage, out permissions);

        if (localPath.StartsWith("/deployment", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.SystemDeploymentManage, out permissions);

        if (localPath.StartsWith("/delivery", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.SystemDeliveryManage, out permissions);

        if (localPath.StartsWith("/alerts", StringComparison.OrdinalIgnoreCase))
            return RequireAny(out permissions, LocalAdminPermissions.SystemMonitorRead, LocalAdminPermissions.AuditRead);

        if (localPath.StartsWith("/tool-specs", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.ToolSpecRead, out permissions);

        if (localPath.Equals("/approvals", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase))
        {
            return RequireAny(out permissions, LocalAdminPermissions.ApprovalAdminManage, LocalAdminPermissions.AuditRead);
        }

        if (localPath.StartsWith("/approvals", StringComparison.OrdinalIgnoreCase))
            return Require(LocalAdminPermissions.ApprovalAdminManage, out permissions);

        superAdminOnly = true;
        return true;
    }

    private static string NormalizeLocalAdminPath(string path)
    {
        var value = string.IsNullOrWhiteSpace(path) ? "/" : path;
        var marker = "/local-admin";
        var index = value.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
            value = value[(index + marker.Length)..];
        if (string.IsNullOrWhiteSpace(value))
            return "/";
        return value.StartsWith("/", StringComparison.Ordinal) ? value : "/" + value;
    }

    private static bool Require(string permission, out string[] permissions)
    {
        permissions = new[] { permission };
        return true;
    }

    private static bool RequireAny(out string[] permissions, params string[] required)
    {
        permissions = required;
        return true;
    }

    private static string BuildLocalAdminApproverId(LocalAdminSession session)
        => $"local-admin:{session.OperatorId}";

    private static string GetString(JsonElement body, string name, string defaultValue = "")
        => body.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? defaultValue : defaultValue;

    private static string? GetOptionalString(JsonElement body, string name)
        => body.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int GetInt(JsonElement body, string name, int defaultValue)
        => body.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value) ? value : defaultValue;

    private static bool GetBool(JsonElement body, string name, bool defaultValue)
        => body.TryGetProperty(name, out var prop) ? prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => defaultValue
        } : defaultValue;

    private static DateTime? TryGetDateTime(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        return DateTime.TryParse(prop.GetString(), out var parsed) ? parsed : null;
    }

    private static string GetRawJson(JsonElement body, string name, string defaultJson)
    {
        if (!body.TryGetProperty(name, out var prop))
            return defaultJson;
        return prop.ValueKind == JsonValueKind.String ? (prop.GetString() ?? defaultJson) : prop.GetRawText();
    }

    private static AzureIisDeploymentBuildInput BuildDeploymentInput(JsonElement body, string targetId, string projectPath)
        => new()
        {
            RequestId = body.TryGetProperty("request_id", out var requestIdProp)
                ? requestIdProp.GetString() ?? BrokerCore.IdGen.New("dreq")
                : BrokerCore.IdGen.New("dreq"),
            CapabilityId = "deploy.azure-vm-iis",
            Route = "deploy_azure_vm_iis",
            PrincipalId = "prn_dashboard",
            TaskId = "task_dashboard",
            SessionId = "local_admin",
            TargetId = targetId,
            ProjectPath = projectPath
        };

    private static BrowserExecutionRequestBuildInput BuildBrowserRequestBuildInput(JsonElement body, IReadOnlyDictionary<string, string> values)
        => new()
        {
            RequestId = body.TryGetProperty("request_id", out var requestIdProp)
                ? requestIdProp.GetString() ?? BrokerCore.IdGen.New("breq")
                : BrokerCore.IdGen.New("breq"),
            CapabilityId = values["capability_id"],
            Route = values["route"],
            PrincipalId = values["principal_id"],
            TaskId = values["task_id"],
            SessionId = values["session_id"],
            StartUrl = values["start_url"],
            IntendedActionLevel = values["intended_action_level"],
            ArgumentsJson = body.TryGetProperty("arguments_json", out var argsProp) ? argsProp.GetRawText() : "{}",
            ScopeJson = body.TryGetProperty("scope_json", out var scopeProp) ? scopeProp.GetRawText() : "{}",
            SiteBindingId = GetOptionalString(body, "site_binding_id"),
            UserGrantId = GetOptionalString(body, "user_grant_id"),
            SystemBindingId = GetOptionalString(body, "system_binding_id"),
            SessionLeaseId = GetOptionalString(body, "session_lease_id")
        };
}
