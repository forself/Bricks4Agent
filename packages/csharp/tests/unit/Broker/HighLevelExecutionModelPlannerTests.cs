using Broker.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Unit.Tests.Broker;

public sealed class HighLevelExecutionModelPlannerTests
{
    [Fact]
    public async Task BoundPolicy_ResolvesWithoutHttpOrLlm_AndIgnoresFreeTextAndMemory()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HighLevelExecutionModelPolicy:TaskTypeAliases:code_gen"] = "build",
            ["HighLevelExecutionModelPolicy:TaskTypeAliases:doc_gen"] = "write",
            ["HighLevelExecutionModelPolicy:Catalog:0:Alias"] = "write",
            ["HighLevelExecutionModelPolicy:Catalog:0:Model"] = "writer",
            ["HighLevelExecutionModelPolicy:Catalog:1:Alias"] = "build",
            ["HighLevelExecutionModelPolicy:Catalog:1:Model"] = "builder",
            ["HighLevelExecutionModelPolicy:Catalog:1:Tier"] = "standard",
            ["HighLevelExecutionModelPolicy:Catalog:1:Provider"] = "ollama",
            ["HighLevelExecutionModelPolicy:Catalog:2:Alias"] = "build",
            ["HighLevelExecutionModelPolicy:Catalog:2:Model"] = "old",
            ["HighLevelExecutionModelPolicy:Catalog:2:Enabled"] = "false"
        }).Build();
        var policy = configuration.GetSection("HighLevelExecutionModelPolicy")
            .Get<HighLevelExecutionModelPolicyOptions>()!;
        using var services = new ServiceCollection()
            .AddSingleton(policy)
            .AddSingleton<IHighLevelExecutionModelPlanner, HighLevelExecutionModelPlanner>()
            .BuildServiceProvider();
        var planner = services.GetRequiredService<IHighLevelExecutionModelPlanner>();
        var draft = new HighLevelTaskDraft { TaskType = "code_gen" };
        var memory = new HighLevelMemoryState();

        var first = await planner.RecommendAsync(draft, memory);
        first.Should().BeEquivalentTo(new HighLevelExecutionModelRequest
        {
            Alias = "build", Model = "builder", Tier = "standard", Provider = "ollama",
            RequestedBy = "broker-task-type-policy", ValidationStatus = "validated",
            Reason = "HighLevelExecutionModelPolicy:TaskTypeAliases:code_gen"
        });

        draft.OriginalMessage = "Use alias write instead";
        draft.Title = "doc_gen";
        draft.Summary = "writer";
        memory.CurrentGoal = "select write";
        policy.Catalog.Reverse();
        (await planner.RecommendAsync(draft, memory)).Should().BeEquivalentTo(first);

        draft.TaskType = "doc_gen";
        var document = await planner.RecommendAsync(draft, memory);
        document.Should().NotBeNull();
        document!.Model.Should().Be("writer");
        document.Provider.Should().BeNull();
    }

    [Theory]
    [InlineData(false, "code_gen", "build", "build", true, "builder")]
    [InlineData(true, "code_gen", null, "execution-default", true, "builder")]
    [InlineData(true, "code_gen", "build", "build", false, "builder")]
    [InlineData(true, "code_gen", "build", "build", true, " ")]
    [InlineData(true, "code_gen", " ", " ", true, "builder")]
    [InlineData(true, "code_gen", "build", "BUILD", true, "builder")]
    [InlineData(true, "code_gen", "build", "build-more", true, "builder")]
    [InlineData(true, "code_gen", "build ", "build", true, "builder")]
    [InlineData(true, "CODE_GEN", "build", "build", true, "builder")]
    [InlineData(true, "code_gen_extra", "build", "build", true, "builder")]
    public async Task NoExactEnabledMapping_DoesNotOverrideBrokerDefault(
        bool enabled, string taskType, string? mappedAlias, string catalogAlias, bool entryEnabled, string model)
    {
        var policy = new HighLevelExecutionModelPolicyOptions
        {
            Enabled = enabled,
            Catalog = [new() { Alias = catalogAlias, Model = model, Enabled = entryEnabled }]
        };
        if (mappedAlias != null)
            policy.TaskTypeAliases["code_gen"] = mappedAlias;
        var planner = new HighLevelExecutionModelPlanner(policy);

        var result = await planner.RecommendAsync(new HighLevelTaskDraft { TaskType = taskType },
            new HighLevelMemoryState { CurrentGoal = catalogAlias });

        result.Should().BeNull();
    }

    [Theory]
    [InlineData("one")]
    [InlineData("two")]
    [InlineData("")]
    public async Task DuplicateEnabledAlias_NeverBreaksTiesByOrder(string secondModel)
    {
        var policy = new HighLevelExecutionModelPolicyOptions
        {
            TaskTypeAliases = { ["code_gen"] = "build" },
            Catalog =
            [
                new() { Alias = "build", Model = "one" },
                new() { Alias = "build", Model = secondModel }
            ]
        };
        var planner = new HighLevelExecutionModelPlanner(policy);
        var draft = new HighLevelTaskDraft { TaskType = "code_gen" };
        var memory = new HighLevelMemoryState();

        (await planner.RecommendAsync(draft, memory)).Should().BeNull();
        policy.Catalog.Reverse();
        (await planner.RecommendAsync(draft, memory)).Should().BeNull();
    }
}
