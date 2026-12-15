using BrokerCore.Data;
using BrokerCore.Models;
using Unit.Tests.Helpers;

namespace Unit.Tests.Core;

public sealed class ExecutorRoleMigrationTests
{
    [Theory]
    [InlineData("[\"code_gen\",\"doc_gen\"]", 1, true)]
    [InlineData("[\"code_gen\",\"doc_gen\"]", 2, false)]
    [InlineData("[\"code_gen\"]", 1, false)]
    public void Initialize_UpgradesOnlyTheLegacyExecutorSeed(string taskTypes, int version, bool upgraded)
    {
        using var db = TestDb.CreateInMemory();
        var executor = db.Get<Role>("role_executor")!;
        var capabilities = executor.DefaultCapabilityIds;
        executor.Version = version;
        executor.AllowedTaskTypes = taskTypes;
        db.Update(executor);

        var initializer = new BrokerDbInitializer(db);
        initializer.Initialize();
        initializer.Initialize();

        var result = db.Get<Role>(executor.RoleId)!;
        result.AllowedTaskTypes.Should().Be(upgraded ? "[\"code_gen\",\"system_scaffold\",\"doc_gen\"]" : taskTypes);
        result.DefaultCapabilityIds.Should().Be(capabilities);
        result.Version.Should().Be(version);
    }
}
