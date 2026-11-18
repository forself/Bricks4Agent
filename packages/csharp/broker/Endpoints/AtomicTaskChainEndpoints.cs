using Broker.Helpers;
using BrokerCore.Models;
using BrokerCore.Services;

namespace Broker.Endpoints;

public static class AtomicTaskChainEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        var chains = group.MapGroup("/atomic-task-chains");

        chains.MapGet("/", (
            IAtomicTaskChainStore store,
            int limit = 50,
            string? state = null,
            string? task_id = null,
            string? plan_id = null) =>
        {
            if (!TryParseState(state, out var parsedState, out var error))
                return Results.BadRequest(ApiResponseHelper.Error(error!));

            return Results.Ok(ApiResponseHelper.Success(BuildListPayload(
                store,
                limit,
                parsedState,
                task_id,
                plan_id)));
        });

        chains.MapGet("/{chainId}", (IAtomicTaskChainStore store, string chainId) =>
        {
            var detail = BuildDetailPayload(store, Uri.UnescapeDataString(chainId));
            return detail is null
                ? Results.NotFound(ApiResponseHelper.Error("Atomic task chain not found.", 404))
                : Results.Ok(ApiResponseHelper.Success(detail));
        });
    }

    public static object BuildListPayload(
        IAtomicTaskChainStore store,
        int limit,
        AtomicTaskChainState? state = null,
        string? taskId = null,
        string? planId = null)
    {
        var items = ResolveChains(store, limit, state, taskId, planId)
            .Select(ToSummary)
            .ToList();

        return new
        {
            total = items.Count,
            items
        };
    }

    public static object? BuildDetailPayload(IAtomicTaskChainStore store, string chainId)
    {
        var chain = store.GetChain(chainId);
        if (chain is null)
            return null;

        var steps = store.GetSteps(chain.ChainId)
            .Select(step => new
            {
                step_id = step.StepId,
                ordinal = step.Ordinal,
                proposition = step.Proposition,
                behavior = step.Behavior,
                subject = step.Subject,
                @object = step.Object,
                capability_id = step.CapabilityId,
                route = step.Route,
                expected_effect = step.ExpectedEffect,
                evidence_ref = step.EvidenceRef,
                dependencies_json = step.DependenciesJson,
                compiled_node_json = step.CompiledNodeJson,
                policy_risk_summary = step.PolicyRiskSummary,
                created_at = step.CreatedAt
            })
            .ToList();

        var verifications = store.GetVerificationRecords(chain.ChainId)
            .Select(record => new
            {
                verification_id = record.VerificationId,
                phase = record.Phase.ToString(),
                decision = record.Decision.ToString(),
                score = record.Score,
                model_name = record.ModelName,
                evidence_digest = record.EvidenceDigest,
                raw_response_or_reason = record.RawResponseOrReason,
                created_at = record.CreatedAt
            })
            .ToList();

        return new
        {
            chain = ToSummary(chain),
            steps,
            verifications
        };
    }

    public static bool TryParseState(
        string? state,
        out AtomicTaskChainState? parsedState,
        out string? error)
    {
        parsedState = null;
        error = null;
        if (string.IsNullOrWhiteSpace(state))
            return true;

        if (Enum.TryParse<AtomicTaskChainState>(state, ignoreCase: true, out var parsed))
        {
            parsedState = parsed;
            return true;
        }

        if (int.TryParse(state, out var value) &&
            Enum.IsDefined(typeof(AtomicTaskChainState), value))
        {
            parsedState = (AtomicTaskChainState)value;
            return true;
        }

        error = $"Unknown atomic chain state: {state}";
        return false;
    }

    private static IReadOnlyList<AtomicTaskChain> ResolveChains(
        IAtomicTaskChainStore store,
        int limit,
        AtomicTaskChainState? state,
        string? taskId,
        string? planId)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
            return FilterState(store.ListByTask(taskId), state, limit);

        if (!string.IsNullOrWhiteSpace(planId))
            return FilterState(store.ListByPlan(planId), state, limit);

        return store.ListRecent(limit, state);
    }

    private static IReadOnlyList<AtomicTaskChain> FilterState(
        IEnumerable<AtomicTaskChain> chains,
        AtomicTaskChainState? state,
        int limit)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        return chains
            .Where(chain => !state.HasValue || chain.State == state.Value)
            .OrderByDescending(chain => chain.CreatedAt)
            .Take(safeLimit)
            .ToList();
    }

    private static object ToSummary(AtomicTaskChain chain) => new
    {
        chain_id = chain.ChainId,
        task_id = chain.TaskId,
        plan_id = chain.PlanId,
        session_id = chain.SessionId,
        source_digest = chain.SourceDigest,
        state = chain.State.ToString(),
        created_at = chain.CreatedAt,
        updated_at = chain.UpdatedAt
    };
}
