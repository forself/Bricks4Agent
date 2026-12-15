using Broker.Helpers;
using Broker.Services;
using System.Text.Json;

namespace Broker.Endpoints;

public static class HighLevelEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        var highLevel = group.MapGroup("/high-level");
        // line-worker 的三條路由（process、notifications/pending、notifications/complete）以 worker 簽章驗證；
        // 其餘路由是管理操作，需管理員的 scoped token（RequireBrokerAdmin 不作用於 worker 簽章端點）。
        var line = highLevel.MapGroup("/line").RequireBrokerAdmin();

        line.MapPost("/process", async (HttpContext ctx, HighLevelCoordinator coordinator, CancellationToken cancellationToken) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequiredFields(body, new[] { "user_id", "message" }, out var values, out var err))
            {
                return err!;
            }

            byte[]? photo=null;
            if(body.TryGetProperty("photo",out var image)&&image.ValueKind!=JsonValueKind.Null){
                if(values["message"]!="/照片VR"||image.ValueKind!=JsonValueKind.String||image.GetString()!.Length>819200||
                   !image.TryGetBytesFromBase64(out photo)||photo.Length is <12 or >614400)
                    return Results.BadRequest(ApiResponseHelper.Error("Invalid LINE photo.",400));
            }
            var result = await coordinator.ProcessLineMessageAsync(
                values["user_id"],
                values["message"],
                cancellationToken, ReadMillis(body,"event_ms"),photo,body.TryGetProperty("preview",out var preview)&&preview.ValueKind==JsonValueKind.True);

            return Results.Ok(ApiResponseHelper.Success(new
            {
                mode = result.Mode.ToString().ToLowerInvariant(),
                effective_user_id = result.EffectiveUserId,
                reply = result.Reply,
                work_package_token = result.WorkPackageToken,
                follow_up_messages = result.FollowUpMessages,
                error = result.Error,
                decision_reason = result.DecisionReason,
                history_count = result.HistoryCount,
                draft_cleared = result.DraftCleared,
                draft = result.Draft,
                created_task = result.CreatedTask,
                created_plan = result.CreatedPlan,
                handoff = result.Handoff,
                atomic_chain_id = result.AtomicChainId,
                atomic_chain_state = result.AtomicChainState,
                rag_snippets = result.RagSnippets
            }));
        }).WithBrokerAuthPolicy(BrokerAuthPolicy.WorkerSignature);

        line.MapPost("/profile", (HttpContext ctx, HighLevelCoordinator coordinator) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "user_id", out var userId, out var err))
            {
                return err!;
            }

            var profile = coordinator.GetLineUserProfile(userId);
            if (profile == null)
            {
                return Results.NotFound(ApiResponseHelper.Error("Profile not found.", 404));
            }

            return Results.Ok(ApiResponseHelper.Success(profile));
        });

        line.MapPost("/draft", (HttpContext ctx, HighLevelCoordinator coordinator) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "user_id", out var userId, out var err))
            {
                return err!;
            }

            var draft = coordinator.GetLineDraft(userId);
            if (draft == null)
            {
                return Results.NotFound(ApiResponseHelper.Error("Draft not found.", 404));
            }

            return Results.Ok(ApiResponseHelper.Success(draft));
        });

        line.MapGet("/users", (HighLevelCoordinator coordinator) =>
        {
            var users = coordinator.ListLineUsers();
            return Results.Ok(ApiResponseHelper.Success(new
            {
                total = users.Count,
                users
            }));
        });

        line.MapPost("/users/permissions", (HttpContext ctx, HighLevelCoordinator coordinator) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "user_id", out var userId, out var err))
            {
                return err!;
            }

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

            if (updated == null)
            {
                return Results.NotFound(ApiResponseHelper.Error("Profile not found.", 404));
            }

            return Results.Ok(ApiResponseHelper.Success(updated));
        });

        line.MapGet("/registration-policy", (HighLevelCoordinator coordinator) =>
            Results.Ok(ApiResponseHelper.Success(new
            {
                policy = coordinator.GetLineAnonymousRegistrationPolicy()
            })));

        line.MapPost("/registration-policy", (HttpContext ctx, HighLevelCoordinator coordinator) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequired(body, "policy", out var policy, out var err))
            {
                return err!;
            }

            var updated = coordinator.SetLineAnonymousRegistrationPolicy(policy);
            return Results.Ok(ApiResponseHelper.Success(new
            {
                policy = updated
            }));
        });

        line.MapPost("/users/registration/review", (HttpContext ctx, HighLevelCoordinator coordinator) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequiredFields(body, new[] { "user_id", "action" }, out var values, out var err))
            {
                return err!;
            }

            var note = body.TryGetProperty("note", out var noteProp) && noteProp.ValueKind == JsonValueKind.String
                ? noteProp.GetString()
                : null;
            var reviewed = coordinator.ReviewLineUserRegistration(values["user_id"], values["action"], note);
            if (reviewed == null)
            {
                return Results.NotFound(ApiResponseHelper.Error("Profile not found.", 404));
            }

            return Results.Ok(ApiResponseHelper.Success(reviewed));
        });

        line.MapGet("/notifications/pending", (HighLevelCoordinator coordinator, int limit = 20) =>
            Results.Ok(ApiResponseHelper.Success(new
            {
                total = coordinator.ListPendingLineNotifications(limit).Count,
                notifications = coordinator.ListPendingLineNotifications(limit)
            })))
            .WithBrokerAuthPolicy(BrokerAuthPolicy.WorkerSignature);

        line.MapPost("/notifications/complete", (HttpContext ctx, HighLevelCoordinator coordinator) =>
        {
            var body = RequestBodyHelper.GetBody(ctx);
            if (!RequestBodyHelper.TryGetRequiredFields(body, new[] { "notification_id", "status" }, out var values, out var err))
            {
                return err!;
            }

            var error = body.TryGetProperty("error", out var errorProp) && errorProp.ValueKind == JsonValueKind.String
                ? errorProp.GetString()
                : null;
            var completed = coordinator.CompleteLineNotification(values["notification_id"], values["status"], error,ReadMillis(body,"delivered_ms"));
            if (completed == null)
            {
                return Results.NotFound(ApiResponseHelper.Error("Notification not found.", 404));
            }

            return Results.Ok(ApiResponseHelper.Success(completed));
        }).WithBrokerAuthPolicy(BrokerAuthPolicy.WorkerSignature);
    }
    private static long? ReadMillis(JsonElement body,string key) =>
        body.TryGetProperty(key,out var value) && value.ValueKind==JsonValueKind.Number && value.TryGetInt64(out var ms) && ms>0 ? ms:null;
}
