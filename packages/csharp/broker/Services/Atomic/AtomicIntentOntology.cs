using BrokerCore.Services;

namespace Broker.Services.Atomic;

public sealed class AtomicIntentOntology
{
    public IReadOnlyList<AtomicIntentTemplate> Templates { get; init; } = [];
    public IReadOnlySet<string> Behaviors { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> Subjects { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> Objects { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public AtomicIntentTemplate? FindTemplate(string taskType) =>
        Templates.FirstOrDefault(template => string.Equals(template.TaskType, taskType, StringComparison.OrdinalIgnoreCase));
}
