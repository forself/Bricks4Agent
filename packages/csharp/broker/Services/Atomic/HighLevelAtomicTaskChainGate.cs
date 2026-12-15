using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Broker.Services.Atomic;

public sealed class HighLevelAtomicTaskChainGate
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HighLevelPropositionDecomposer _decomposer;
    private readonly IAtomicTaskChainCompiler _compiler;
    private readonly IAtomicTaskChainValidator _validator;
    private readonly IAtomicTaskChainStore _store;
    private readonly AtomicTaskChainVerifier _verifier;
    private readonly IAtomicTaskChainMaterializer _materializer;
    private readonly IPlanEngine _planEngine;
    private readonly IPlanService _planService;
    private readonly IBrokerService _brokerService;
    private readonly AtomicTaskChainResponseComposer _responseComposer;
    private readonly ILogger<HighLevelAtomicTaskChainGate> _logger;

    public HighLevelAtomicTaskChainGate(
        HighLevelPropositionDecomposer decomposer,
        IAtomicTaskChainCompiler compiler,
        IAtomicTaskChainValidator validator,
        IAtomicTaskChainStore store,
        AtomicTaskChainVerifier verifier,
        IAtomicTaskChainMaterializer materializer,
        IPlanEngine planEngine,
        IPlanService planService,
        IBrokerService brokerService,
        AtomicTaskChainResponseComposer responseComposer,
        ILogger<HighLevelAtomicTaskChainGate> logger)
    {
        _decomposer = decomposer;
        _compiler = compiler;
        _validator = validator;
        _store = store;
        _verifier = verifier;
        _materializer = materializer;
        _planEngine = planEngine;
        _planService = planService;
        _brokerService = brokerService;
        _responseComposer = responseComposer;
        _logger = logger;
    }

    public async Task<HighLevelAtomicTaskChainGateResult> ExecuteAsync(
        HighLevelTaskDraft draft,
        HighLevelUserProfile profile,
        string principalId,
        CancellationToken cancellationToken = default,
        bool userConfirmed = false)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(profile);

        var traceId = BrokerCore.IdGen.New("trace");
        var template = _decomposer.Decompose(draft.TaskType);
        var scope = new AtomicTaskScope
        {
            Root = ResolveScopeRoot(draft),
            Channel = draft.Channel,
            UserId = draft.UserId
        };

        var compiled = _compiler.Compile(new AtomicTaskChainCompileRequest
        {
            PrincipalId = principalId,
            TraceId = traceId,
            Scope = scope,
            Template = template,
            ArgsJson = BuildArtifactArgs(draft, profile)
        });

        var candidate = _store.CreateCandidateChain(
            ComputeDigest(draft.OriginalMessage, draft.TaskType, compiled.AtomicSteps),
            compiled.AtomicSteps.Select(step => new AtomicTaskStep
            {
                StepId = step.StepId,
                Ordinal = step.Ordinal,
                Proposition = step.Proposition,
                Behavior = step.Behavior,
                Subject = step.Subject,
                Object = step.Object,
                CapabilityId = step.Capability.CapabilityId,
                Route = step.Capability.Route,
                PayloadJson = step.Payload,
                ExpectedEffect = $"execute {step.Capability.Route}",
                EvidenceRef = step.PayloadRoute,
                DependenciesJson = JsonSerializer.Serialize(step.DependsOnStepIds, JsonOptions),
                CompiledNodeJson = JsonSerializer.Serialize(
                    compiled.PlanNodes.FirstOrDefault(node => node.NodeId == step.StepId),
                    JsonOptions),
                PolicyRiskSummary = "atomic high-level production capability"
            }));

        var validation = _validator.Validate(compiled);
        if (!validation.IsValid || compiled.AtomicSteps.Count != 1 || compiled.PlanNodes.Count != 1 ||
            compiled.PlanNodes[0].RequestPayload != compiled.AtomicSteps[0].Payload ||
            compiled.PlanNodes[0].CapabilityId != compiled.AtomicSteps[0].Capability.CapabilityId)
        {
            _store.UpdateState(candidate.ChainId, AtomicTaskChainState.DeterministicallyDenied);
            return HighLevelAtomicTaskChainGateResult.Denied(
                candidate.ChainId,
                AtomicTaskChainState.DeterministicallyDenied,
                "atomic_validation_denied",
                validation.IsValid ? "Expected a single matching atomic plan node." : string.Join("; ", validation.Errors));
        }

        var step = compiled.AtomicSteps.Single();
        var evidence = new AtomicEvidence(draft.TaskType, step.Capability.CapabilityId, step.PayloadRoute,
            compiled.Scope.Root, principalId, userConfirmed, JsonSerializer.SerializeToElement(draft, JsonOptions), step.Payload);
        var preVerification = await VerifyPreDispatchAsync(candidate.ChainId, draft, compiled,
            JsonSerializer.Serialize(evidence), cancellationToken);
        _store.AddVerificationRecord(preVerification.ToRecord(candidate.ChainId));
        if (preVerification.Decision != AtomicVerificationDecision.Allow)
        {
            _store.UpdateState(candidate.ChainId, AtomicTaskChainState.PreVerificationDenied);
            return HighLevelAtomicTaskChainGateResult.Denied(
                candidate.ChainId,
                AtomicTaskChainState.PreVerificationDenied,
                "atomic_preverification_denied",
                preVerification.RawResponseOrReason);
        }

        _store.UpdateState(candidate.ChainId, AtomicTaskChainState.Preverified);
        var materialized = _materializer.Materialize(candidate.ChainId, compiled);
        if (!materialized.Succeeded)
        {
            return HighLevelAtomicTaskChainGateResult.Denied(
                candidate.ChainId,
                AtomicTaskChainState.MaterializationFailed,
                "atomic_materialization_failed",
                materialized.Error ?? "materialization failed");
        }

        var taskId = materialized.TaskId
            ?? throw new InvalidOperationException("Atomic materializer succeeded without task id.");
        var planId = materialized.PlanId
            ?? throw new InvalidOperationException("Atomic materializer succeeded without plan id.");
        var sessionId = materialized.SessionId
            ?? throw new InvalidOperationException("Atomic materializer succeeded without session id.");

        _store.UpdateState(candidate.ChainId, AtomicTaskChainState.Running);
        var executedPlan = await _planEngine.SubmitAndExecuteAsync(
            planId,
            principalId,
            sessionId,
            traceId,
            cancellationToken);

        // The coordinator has already presented this draft and received the owner's
        // explicit confirmation. Record that decision through the normal approval
        // service; never satisfy an admin, dual, or unrelated approval this way.
        if (userConfirmed && executedPlan.State == PlanState.Paused)
        {
            await CompleteConfirmedUserApprovalAsync(
                _brokerService, _planService, executedPlan, principalId, sessionId, cancellationToken);
            executedPlan = _planService.GetPlan(planId)!;
        }

        var chainState = executedPlan.State switch
        {
            PlanState.Completed => AtomicTaskChainState.Completed,
            PlanState.Paused => AtomicTaskChainState.PausedForApproval,
            PlanState.Failed or PlanState.Cancelled => AtomicTaskChainState.Failed,
            _ => AtomicTaskChainState.Running
        };

        if (chainState != AtomicTaskChainState.Completed)
            _store.UpdateState(candidate.ChainId, chainState);

        string? reply = null;
        ArtifactReply? artifactReply = null;
        if (executedPlan.State == PlanState.Completed)
        {
            var completion = executedPlan.PlanId == planId && executedPlan.TaskId == taskId
                ? CollectCompletion(planId, taskId, sessionId, evidence) : null;
            var postVerification = await VerifyPostCompletionAsync(
                candidate.ChainId,
                draft,
                compiled,
                JsonSerializer.Serialize(evidence with { Completion = completion }),
                cancellationToken);
            _store.AddVerificationRecord(postVerification.ToRecord(candidate.ChainId));

            if (postVerification.Decision == AtomicVerificationDecision.Allow)
            {
                _store.UpdateState(candidate.ChainId, AtomicTaskChainState.Completed);
            }
            else
            {
                chainState = AtomicTaskChainState.PostVerificationDenied;
                _store.UpdateState(candidate.ChainId, chainState);
            }

            if (postVerification.Decision == AtomicVerificationDecision.Allow && completion != null)
                artifactReply = TryBuildArtifactReply([completion.Result]);
            reply = postVerification.Decision == AtomicVerificationDecision.Allow && artifactReply is not null
                ? artifactReply.Reply
                : _responseComposer.ComposeFinalResponse(postVerification);
        }

        _logger.LogInformation(
            "Atomic high-level gate chain={ChainId} task={TaskId} plan={PlanId} state={State}",
            candidate.ChainId,
            taskId,
            planId,
            chainState);

        return new HighLevelAtomicTaskChainGateResult
        {
            Accepted = true,
            ChainId = candidate.ChainId,
            ChainState = chainState,
            TaskId = taskId,
            PlanId = planId,
            SessionId = sessionId,
            TraceId = traceId,
            Reply = reply,
            FollowUpMessages = artifactReply?.FollowUpMessages
        };
    }

    internal static async Task CompleteConfirmedUserApprovalAsync(
        IBrokerService broker, IPlanService plans, Plan plan, string principalId,
        string sessionId, CancellationToken cancellationToken)
    {
        var nodes = plans.GetNodes(plan.PlanId);
        // Current atomic chains have exactly one capability. Multi-node workflows
        // need a fresh confirmation for each later operation.
        if (nodes.Count != 1 || nodes[0].State != NodeState.WaitingApproval) return;
        var node = nodes[0];
        var approval = broker.ListPendingApprovalsForApprover(principalId, isAdmin: false)
            .SingleOrDefault(item => item.RequestId == node.RequestId &&
                item.TaskId == plan.TaskId && item.SessionId == sessionId &&
                item.CapabilityId == node.CapabilityId &&
                item.ApproverTier == ApproverTier.User && item.RequiredApprovalCount == 1 &&
                item.OwnerPrincipalId == principalId);
        if (approval is null) return;
        cancellationToken.ThrowIfCancellationRequested();
        var result = await broker.ApproveExecutionAsync(approval.ApprovalId, principalId,
            "Owner explicitly confirmed the reviewed high-level draft.", isAdmin: false);
        if (result?.ExecutionState == ExecutionState.Succeeded)
        {
            plans.UpdateNodeState(node.NodeId, NodeState.Succeeded, result.RequestId);
            plans.CreateCheckpoint(plan.PlanId, node.NodeId, JsonSerializer.Serialize(new
            {
                requestId = result.RequestId, approvalId = approval.ApprovalId,
                nodeState = NodeState.Succeeded.ToString()
            }));
            plans.UpdatePlanState(plan.PlanId, PlanState.Completed);
        }
        else if (result?.ExecutionState is ExecutionState.Failed or ExecutionState.Denied)
        {
            plans.UpdateNodeState(node.NodeId, NodeState.Failed, result.RequestId);
            plans.UpdatePlanState(plan.PlanId, PlanState.Failed);
        }
    }

    private async Task<AtomicTaskChainVerificationResult> VerifyPreDispatchAsync(
        string chainId,
        HighLevelTaskDraft draft,
        AtomicTaskChainDraft compiled,
        string evidence,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _verifier.VerifyPreDispatchAsync(new AtomicTaskChainVerificationRequest
            {
                ChainId = chainId,
                Proposition = string.Join("\n", compiled.AtomicSteps.Select(step => step.Proposition)),
                Purpose = ResolvePurpose(draft),
                Evidence = evidence
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            return AtomicTaskChainVerificationResult.Denied(
                AtomicVerificationPhase.Pre,
                string.Empty,
                string.Empty,
                $"Atomic pre-dispatch verifier unavailable: {ex.Message}");
        }
    }

    private async Task<AtomicTaskChainVerificationResult> VerifyPostCompletionAsync(
        string chainId,
        HighLevelTaskDraft draft,
        AtomicTaskChainDraft compiled,
        string evidence,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _verifier.VerifyPostCompletionAsync(new AtomicTaskChainVerificationRequest
            {
                ChainId = chainId,
                Proposition = string.Join("\n", compiled.AtomicSteps.Select(step => step.Proposition)),
                Purpose = ResolvePurpose(draft),
                Evidence = evidence
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            return AtomicTaskChainVerificationResult.Denied(
                AtomicVerificationPhase.Post,
                string.Empty,
                string.Empty,
                $"Atomic post-completion verifier unavailable: {ex.Message}");
        }
    }

    private AtomicCompletion? CollectCompletion(string planId, string taskId, string sessionId, AtomicEvidence evidence)
    {
        var nodes = _planService.GetNodes(planId);
        if (nodes.Count != 1) return null;
        var node = nodes[0];
        if (node.PlanId != planId || node.State != NodeState.Succeeded || string.IsNullOrWhiteSpace(node.RequestId) ||
            node.CapabilityId != evidence.CapabilityId || node.RequestPayload != evidence.Payload) return null;
        var request = _brokerService.GetExecutionRequest(node.RequestId);
        if (request == null || request.RequestId != node.RequestId || request.TaskId != taskId ||
            request.SessionId != sessionId || request.PrincipalId != evidence.Principal ||
            request.CapabilityId != evidence.CapabilityId || request.RequestPayload != evidence.Payload ||
            request.ExecutionState != ExecutionState.Succeeded || string.IsNullOrWhiteSpace(request.ResultPayload)) return null;
        return new AtomicCompletion(planId, taskId, request.RequestId, request.ExecutionState, request.ResultPayload);
    }

    internal static ArtifactReply? TryBuildArtifactReply(IReadOnlyList<string> payloads)
    {
        foreach (var payload in payloads)
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                // Handlers serialize CLR property names; stored/API evidence can use
                // snake_case. Reuse the coordinator's result-aware, redacted replies.
                var options = root.TryGetProperty("Success", out _) ? null : JsonOptions;
                if (TryGetProperty(root, "ProgressMessages", out _))
                {
                    var result = root.Deserialize<HighLevelSystemScaffoldResult>(options)!;
                    return new ArtifactReply(
                        HighLevelCoordinator.BuildSystemScaffoldReply(result),
                        result.ProgressMessages);
                }

                if (TryGetProperty(root, "SourceUrl", out _))
                {
                    var result = root.Deserialize<HighLevelSiteRebuildResult>(options)!;
                    return new ArtifactReply(HighLevelCoordinator.BuildSiteRebuildReply(result), null);
                }

                if (TryGetProperty(root, "EntryFileName", out _))
                {
                    var result = root.Deserialize<HighLevelCodeArtifactResult>(options)!;
                    return new ArtifactReply(HighLevelCoordinator.BuildCodeArtifactReply(result), null);
                }

                if (TryGetProperty(root, "Format", out _) && TryGetProperty(root, "FileName", out _))
                {
                    var result = root.Deserialize<HighLevelDocumentArtifactResult>(options)!;
                    return new ArtifactReply(HighLevelCoordinator.BuildArtifactReply(result), null);
                }
            }
            catch (JsonException)
            {
            }
        }

        return null;
    }

    internal sealed record ArtifactReply(string Reply, List<string>? FollowUpMessages);

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
            return true;

        var snake = JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
        return root.TryGetProperty(snake, out value);
    }

    private static string BuildArtifactArgs(HighLevelTaskDraft draft, HighLevelUserProfile profile) =>
        JsonSerializer.Serialize(new
        {
            draft,
            profile
        }, JsonOptions);

    private static string ResolveScopeRoot(HighLevelTaskDraft draft)
    {
        if (!string.IsNullOrWhiteSpace(draft.ManagedPaths.ProjectRoot))
            return draft.ManagedPaths.ProjectRoot;
        if (!string.IsNullOrWhiteSpace(draft.ManagedPaths.UserRoot))
            return draft.ManagedPaths.UserRoot;
        if (!string.IsNullOrWhiteSpace(draft.ManagedPaths.AccessRoot))
            return draft.ManagedPaths.AccessRoot;
        return Directory.GetCurrentDirectory();
    }

    private static string ResolvePurpose(HighLevelTaskDraft draft)
    {
        if (!string.IsNullOrWhiteSpace(draft.Description))
            return draft.Description;
        if (!string.IsNullOrWhiteSpace(draft.Summary))
            return draft.Summary;
        return draft.OriginalMessage;
    }

    private static string ComputeDigest(
        string originalMessage,
        string taskType,
        IEnumerable<AtomicTaskStepDefinition> steps)
    {
        var input = JsonSerializer.Serialize(new
        {
            original_message = originalMessage,
            task_type = taskType,
            steps = steps.Select(step => new
            {
                step.Proposition,
                step.Behavior,
                step.Subject,
                step.Object,
                step.Capability.CapabilityId,
                step.Capability.Route
            })
        }, JsonOptions);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }

}

public sealed class HighLevelAtomicTaskChainGateResult
{
    public bool Accepted { get; init; }
    public string ChainId { get; init; } = string.Empty;
    public AtomicTaskChainState ChainState { get; init; }
    public string TaskId { get; init; } = string.Empty;
    public string PlanId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string TraceId { get; init; } = string.Empty;
    public string? Reply { get; init; }
    public List<string>? FollowUpMessages { get; init; }
    public string? Error { get; init; }
    public string? Reason { get; init; }

    public static HighLevelAtomicTaskChainGateResult Denied(
        string chainId,
        AtomicTaskChainState chainState,
        string error,
        string reason) => new()
        {
            Accepted = false,
            ChainId = chainId,
            ChainState = chainState,
            Error = error,
            Reason = reason
        };
}
