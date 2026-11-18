using BrokerCore.Services;

namespace Broker.Services.Atomic;

public sealed class HighLevelPropositionDecomposer
{
    private readonly AtomicIntentOntologyProvider _ontologyProvider;

    public HighLevelPropositionDecomposer(AtomicIntentOntologyProvider ontologyProvider)
    {
        _ontologyProvider = ontologyProvider;
    }

    public AtomicIntentTemplate Decompose(string taskType)
    {
        var ontology = _ontologyProvider.GetOntology();
        var template = ontology.FindTemplate(taskType);
        if (template is null)
            throw new ArgumentException($"Unsupported atomic task type '{taskType}'.", nameof(taskType));

        return template;
    }
}
