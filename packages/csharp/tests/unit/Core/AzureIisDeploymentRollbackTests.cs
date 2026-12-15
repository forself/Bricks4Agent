using System.Security.Cryptography;
using System.Text.Json;
using BrokerCore.Contracts;
using BrokerCore.Data;
using BrokerCore.Models;
using BrokerCore.Services;
using Broker.Services;
using FluentAssertions;
using Xunit;

namespace Unit.Tests.Core;

public class AzureIisDeploymentRollbackTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("b4a-deploy-");
    private readonly FakeSecretResolver _secrets = new();
    private readonly FakeSharedContext _evidence = new();

    public void Dispose() => _root.Delete(recursive: true);

    // ── Script builder: backup + rollback are deterministic, test directly ──

    [Fact]
    public void DeployScript_BacksUpBeforeOverwrite()
    {
        var script = AzureIisPowerShellScriptBuilder.Build(SampleRequest());

        script.Should().Contain("_b4a_backup");
        // backup copy must appear before the cleanup remove
        var backupIdx = script.IndexOf("Copy-Item -Destination $backupPath", StringComparison.Ordinal);
        var cleanupIdx = script.IndexOf("Get-ChildItem -Path $physicalPath -Force | Remove-Item", StringComparison.Ordinal);
        backupIdx.Should().BeGreaterThan(0);
        cleanupIdx.Should().BeGreaterThan(backupIdx);
    }

    [Fact]
    public void RollbackScript_RestoresBackupAndRestartsPool()
    {
        var script = AzureIisPowerShellScriptBuilder.BuildRollback(SampleRequest());

        script.Should().Contain("if (!(Test-Path $backupPath)) { throw");
        script.Should().Contain("Copy-Item -Destination $physicalPath");
        script.Should().Contain("Start-WebAppPool");
        // must stop the pool before restoring
        var stopIdx = script.IndexOf("Stop-WebAppPool", StringComparison.Ordinal);
        var restoreIdx = script.IndexOf("Copy-Item -Destination $physicalPath", StringComparison.Ordinal);
        stopIdx.Should().BeGreaterThan(0);
        restoreIdx.Should().BeGreaterThan(stopIdx);
    }

    // ── Execution: deploy failure triggers rollback (same path as health fail) ──

    [Fact]
    public async Task RemoteDeployFailure_TriggersRollback()
    {
        var runner = new ScriptedRunner
        {
            DeployExitCode = 1,
            RollbackExitCode = 0
        };
        var service = BuildService(runner, new FakeGate());

        var envelope = await service.ExecuteAsync("deploy.azure-vm-iis", BuildInput(), dryRun: false, CancellationToken.None);

        envelope.Success.Should().BeFalse();
        envelope.Result!.Stage.Should().Be("remote_deploy_rolled_back");
        runner.RanRollback.Should().BeTrue();
    }

    [Fact]
    public async Task RollbackFailure_IsReportedDistinctly()
    {
        var runner = new ScriptedRunner
        {
            DeployExitCode = 1,
            RollbackExitCode = 2
        };
        var service = BuildService(runner, new FakeGate());

        var envelope = await service.ExecuteAsync("deploy.azure-vm-iis", BuildInput(), dryRun: false, CancellationToken.None);

        envelope.Result!.Stage.Should().Be("remote_deploy_rollback_failed");
        runner.RanRollback.Should().BeTrue();
    }

    [Fact]
    public async Task SuccessfulDeployWithoutHealthCheck_DoesNotRollBack()
    {
        var runner = new ScriptedRunner
        {
            DeployExitCode = 0
        };
        var gate = new FakeGate();
        var service = BuildService(runner, gate);

        var envelope = await service.ExecuteAsync("deploy.azure-vm-iis", BuildInput(), dryRun: false, CancellationToken.None);

        envelope.Success.Should().BeTrue();
        envelope.Result!.Stage.Should().Be("deployed");
        runner.RanDeploy.Should().BeTrue();
        runner.RanRollback.Should().BeFalse();
        var candidate = gate.Candidate!;
        candidate.TaskId.Should().Be("global");
        candidate.Kind.Should().Be("deployment");
        candidate.Requirement.Should().Be(".NET publish ZIP for IIS (site_root).");
        candidate.FileName.Should().Be("deploy.zip");
        candidate.FilePath.Should().Be(envelope.Result.PackagePath);
        candidate.Text.Should().BeNull();
        candidate.ExpectedSha256.Should().Be(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(envelope.Result.PackagePath))));
        candidate.Measurements.Should().BeNull();
    }

    [Theory]
    [InlineData("deny", "semantic_mismatch")]
    [InlineData("wrong_hash", "semantic_release_hash_mismatch")]
    [InlineData("missing", "semantic_release_unavailable")]
    [InlineData("exception", "semantic_release_unavailable")]
    public async Task ReleaseFailure_WritesEvidenceBeforeSecretsOrRemoteActions(string mode, string reason)
    {
        var runner = new ScriptedRunner();
        var service = BuildService(runner, mode == "missing" ? null : new FakeGate(mode));

        var result = await service.ExecuteAsync("deploy.azure-vm-iis", BuildInput(), dryRun: false);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("deployment_semantic_rejected");
        File.Exists(Path.Combine(_root.FullName, "deploy.ps1")).Should().BeFalse();
        _secrets.Resolved.Should().BeFalse();
        runner.RanDeploy.Should().BeFalse();
        runner.RanRollback.Should().BeFalse();
        using var evidence = JsonDocument.Parse(_evidence.Content);
        evidence.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        evidence.RootElement.GetProperty("stage").GetString().Should().Be("semantic_release");
        evidence.RootElement.GetProperty("message").GetString().Should().Be(reason);
    }

    [Fact]
    public async Task DryRun_PreparesPreviewWithoutGateOrSecrets()
    {
        var runner = new ScriptedRunner();
        var gate = new FakeGate("deny");
        var service = BuildService(runner, gate);

        var result = await service.ExecuteAsync("deploy.azure-vm-iis", BuildInput(), dryRun: true);

        result.Success.Should().BeTrue();
        result.Result!.Stage.Should().Be("dry_run");
        File.Exists(result.Result.PackagePath).Should().BeTrue();
        result.Result.ScriptPreview.Should().NotBeEmpty();
        gate.Candidate.Should().BeNull();
        _secrets.Resolved.Should().BeFalse();
        runner.RanDeploy.Should().BeFalse();
        runner.RanRollback.Should().BeFalse();
    }

    // ── helpers ──

    private static AzureIisDeploymentRequest SampleRequest() => new()
    {
        RequestId = "req_test",
        TargetId = "target_test",
        VmHost = "vm.example.com",
        SiteName = "Default Web Site",
        DeploymentMode = "site_root",
        PhysicalPath = "C:\\inetpub\\wwwroot\\app",
        AppPoolName = "AppPool",
        RestartSite = true,
        CleanupTarget = true
    };

    private AzureIisDeploymentExecutionService BuildService(ScriptedRunner runner, ISemanticReleaseGate? gate)
    {
        var publishRoot = _root.FullName;
        var publishOutput = Path.Combine(publishRoot, "publish");

        var request = SampleRequest();
        request.ProjectFile = Path.Combine(publishRoot, "App.csproj");
        request.PublishOutputPath = publishOutput;
        request.PackagePath = Path.Combine(publishRoot, "deploy.zip");
        request.SecretRef = "secret/test";
        request.PrincipalId = "system:test";
        request.TaskId = "global";
        // no health check path -> health check skipped

        var db = new BrokerDb("Data Source=:memory:");
        return new AzureIisDeploymentExecutionService(
            new FakeBuilder(request),
            _secrets,
            runner,
            new AzureIisDeploymentHealthCheckService(new HttpClient()),
            _evidence,
            db,
            gate);
    }

    private static AzureIisDeploymentBuildInput BuildInput() => new();

    private sealed class FakeGate(string mode = "allow") : ISemanticReleaseGate
    {
        public ReleaseCandidate? Candidate { get; private set; }

        public Task<ReleaseDecision> CheckAsync(ReleaseCandidate candidate, CancellationToken cancellationToken)
        {
            Candidate = candidate;
            if (mode == "exception")
                throw new InvalidOperationException("private error");
            return Task.FromResult(new ReleaseDecision(mode != "deny", mode == "deny" ? "semantic_mismatch" : "ok",
                mode == "wrong_hash" ? new string('0', 64) : candidate.ExpectedSha256!));
        }
    }

    private sealed class ScriptedRunner : IProcessRunner
    {
        public int DeployExitCode { get; set; }
        public int RollbackExitCode { get; set; }
        public bool RanDeploy { get; private set; }
        public bool RanRollback { get; private set; }

        public Task<ProcessRunResult> RunAsync(ProcessRunSpec spec, CancellationToken cancellationToken = default)
        {
            var args = spec.Arguments ?? string.Empty;
            // dotnet publish
            if (string.Equals(spec.FileName, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(Path.Combine(spec.WorkingDirectory!, "publish", "app.dll"), "binary");
                return Task.FromResult(new ProcessRunResult { ExitCode = 0 });
            }

            if (args.Contains("rollback.ps1", StringComparison.OrdinalIgnoreCase))
            {
                RanRollback = true;
                return Task.FromResult(new ProcessRunResult { ExitCode = RollbackExitCode, StandardError = RollbackExitCode == 0 ? "" : "rollback boom" });
            }

            // deploy.ps1
            RanDeploy = true;
            return Task.FromResult(new ProcessRunResult { ExitCode = DeployExitCode, StandardError = DeployExitCode == 0 ? "" : "deploy boom" });
        }
    }

    private sealed class FakeBuilder : IAzureIisDeploymentRequestBuilder
    {
        private readonly AzureIisDeploymentRequest _request;
        public FakeBuilder(AzureIisDeploymentRequest request) => _request = request;
        public AzureIisDeploymentRequestBuildResult TryBuild(string toolId, AzureIisDeploymentBuildInput input)
            => AzureIisDeploymentRequestBuildResult.Ok(_request);
    }

    private sealed class FakeSecretResolver : IAzureIisDeploymentSecretResolver
    {
        public bool Resolved { get; private set; }
        public AzureIisDeploymentSecret? Resolve(string secretRef)
        {
            Resolved = true;
            return new() { UserName = "deployer", Password = "pw" };
        }
    }

    private sealed class FakeSharedContext : ISharedContextService
    {
        public string Content { get; private set; } = string.Empty;
        public SharedContextEntry Write(string authorPrincipalId, string documentId, string key,
            string contentRef, string contentType, string acl, string? taskId)
        {
            Content = contentRef;
            return new() { DocumentId = documentId, Key = key };
        }
        public SharedContextEntry? ReadLatest(string documentId, string readerPrincipalId) => null;
        public SharedContextEntry? ReadByKey(string key, string? taskId, string readerPrincipalId) => null;
        public List<SharedContextEntry> ListVersions(string documentId, string readerPrincipalId) => new();
        public List<SharedContextEntry> ListByTask(string taskId, string readerPrincipalId) => new();
    }
}
