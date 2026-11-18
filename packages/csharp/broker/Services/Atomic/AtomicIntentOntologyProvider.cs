using BrokerCore.Services;

namespace Broker.Services.Atomic;

public sealed class AtomicIntentOntologyProvider
{
    private static readonly AtomicIntentTemplate[] DeterministicTemplates =
    [
        Template("doc_gen", "generate", "document", "draft", "artifact.document.generate", "artifact_document_generate"),
        Template("code_gen", "generate", "code", "deliverable", "artifact.code.generate", "artifact_code_generate"),
        Template("system_scaffold", "scaffold", "system", "project", "artifact.system_scaffold.generate", "artifact_system_scaffold_generate"),
        Template("site_rebuild", "rebuild", "site", "package", "artifact.site_rebuild.generate", "artifact_site_rebuild_generate")
    ];

    public AtomicIntentOntology GetOntology() => new()
    {
        Templates = DeterministicTemplates,
        Behaviors = DeterministicTemplates.Select(template => template.Behavior).ToHashSet(StringComparer.OrdinalIgnoreCase),
        Subjects = DeterministicTemplates.Select(template => template.Subject).ToHashSet(StringComparer.OrdinalIgnoreCase),
        Objects = DeterministicTemplates.Select(template => template.Object).ToHashSet(StringComparer.OrdinalIgnoreCase)
    };

    private static AtomicIntentTemplate Template(
        string taskType,
        string behavior,
        string subject,
        string @object,
        string capabilityId,
        string route) => new()
    {
        TaskType = taskType,
        Behavior = behavior,
        Subject = subject,
        Object = @object,
        Proposition = $"{behavior} {subject} {@object}",
        Capability = new AtomicCapabilityRoute
        {
            CapabilityId = capabilityId,
            Route = route
        }
    };
}
