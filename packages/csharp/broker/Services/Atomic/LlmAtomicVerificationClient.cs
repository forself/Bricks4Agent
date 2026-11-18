using System.Text.Json;
using System.Text.Json.Nodes;
using BrokerCore.Services;

namespace Broker.Services.Atomic;

public sealed class LlmAtomicVerificationClient : IAtomicVerificationClient
{
    private readonly ILlmProxyService _llm;
    private readonly ILogger<LlmAtomicVerificationClient> _logger;

    public LlmAtomicVerificationClient(
        ILlmProxyService llm,
        ILogger<LlmAtomicVerificationClient> logger)
    {
        _llm = llm;
        _logger = logger;
    }

    public async Task<AtomicVerificationClientResponse> VerifyAsync(
        AtomicTaskChainVerificationPrompt prompt,
        CancellationToken cancellationToken = default)
    {
        if (!_llm.IsEnabled)
            throw new InvalidOperationException("Atomic verifier LLM proxy is disabled.");

        var spec = _llm.BuildRuntimeSpec();
        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = """
You are a stateless verifier for a governed execution broker.
Return only one JSON object. No markdown, no code fences.
Schema:
{
  "decision": "allow" | "deny",
  "score": number,
  "evidence_digest": string,
  "reason": string,
  "overreach": boolean,
  "missing_purpose": boolean,
  "unsupported_claims": []
}
Allow only when the atomic task chain clearly matches the user's purpose and the evidence supports the response.
"""
            },
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = JsonSerializer.Serialize(new
                {
                    phase = prompt.Phase.ToString(),
                    chain_id = prompt.ChainId,
                    proposition = prompt.Proposition,
                    purpose = prompt.Purpose,
                    evidence = prompt.Evidence
                })
            }
        };

        var body = new JsonObject
        {
            ["model"] = spec.DefaultModel,
            ["messages"] = messages,
            ["stream"] = false,
            ["temperature"] = 0
        };

        using var document = JsonDocument.Parse(body.ToJsonString());
        var result = await _llm.ChatAsync(document.RootElement, null, cancellationToken);
        var modelName = string.IsNullOrWhiteSpace(result.Model) ? spec.DefaultModel : result.Model;

        _logger.LogInformation(
            "Atomic verifier returned model={Model} chain={ChainId} phase={Phase}",
            modelName,
            prompt.ChainId,
            prompt.Phase);

        return new AtomicVerificationClientResponse(modelName, result.Content);
    }
}
