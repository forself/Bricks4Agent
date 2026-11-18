using BrokerCore.Models;
using BrokerCore.Services;

namespace Unit.Tests.Core;

public class AtomicExecutionSessionServiceTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void CreateSession_CreatesContainerSessionAndWorkspaceScopedGrantsForDistinctCapabilities(int epoch)
    {
        var sessions = new RecordingSessionService();
        var capabilities = new RecordingCapabilityCatalog();
        var revocations = Substitute.For<IRevocationService>();
        revocations.GetCurrentEpoch().Returns(epoch);
        var service = new AtomicExecutionSessionService(sessions, capabilities, revocations);

        var result = service.CreateSession(new AtomicExecutionSessionRequest
        {
            TaskId = "task_atomic",
            PrincipalId = "principal_line_user",
            Scope = new AtomicTaskScope
            {
                Root = "D:/workspace/project",
                Channel = "line",
                UserId = "user_123"
            },
            CapabilityIds = ["artifact.document.generate", "artifact.document.generate", "artifact.code.generate"]
        });

        result.Session.TaskId.Should().Be("task_atomic");
        result.Session.PrincipalId.Should().Be("principal_line_user");
        result.Session.RoleId.Should().Be("atomic-executor");
        result.Session.EpochAtIssue.Should().Be(epoch);
        sessions.Registered.Should().ContainSingle();

        result.Grants.Select(grant => grant.CapabilityId)
            .Should().BeEquivalentTo(["artifact.document.generate", "artifact.code.generate"]);
        capabilities.CreatedGrants.Should().HaveCount(2);
        capabilities.CreatedGrants.Should().OnlyContain(grant =>
            grant.TaskId == "task_atomic" &&
            grant.SessionId == result.Session.SessionId &&
            grant.PrincipalId == "principal_line_user" &&
            grant.ScopeOverride.Contains("D:/workspace/project", StringComparison.Ordinal) &&
            grant.ScopeOverride.Contains("\"source_channel\":\"line\"", StringComparison.Ordinal) &&
            grant.ScopeOverride.Contains("\"source_user_id\":\"user_123\"", StringComparison.Ordinal));
    }

    private sealed class RecordingSessionService : ISessionService
    {
        public List<ContainerSession> Registered { get; } = [];

        public ContainerSession RegisterSession(
            string taskId,
            string principalId,
            string roleId,
            string tokenJti,
            int currentEpoch,
            string encryptedSessionKey,
            string? registrationCredentialId = null)
        {
            var session = new ContainerSession
            {
                SessionId = "ses_atomic",
                TaskId = taskId,
                PrincipalId = principalId,
                RoleId = roleId,
                TokenJti = tokenJti,
                EpochAtIssue = currentEpoch,
                EncryptedSessionKey = encryptedSessionKey,
                Status = SessionStatus.Active,
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            Registered.Add(session);
            return session;
        }

        public ContainerSession? GetSession(string sessionId) => null;
        public DateTime? Heartbeat(string sessionId, string? newTokenJti = null) => null;
        public bool CloseSession(string sessionId, string reason) => false;
        public bool RevokeSession(string sessionId, string reason, string revokedBy) => false;
        public int RevokeSessionsByTask(string taskId, string reason, string revokedBy) => 0;
        public IReadOnlyList<string> RevokeSessionsByCredential(string registrationCredentialId, string reason, string revokedBy) => [];
        public IReadOnlyList<string> RevokeSessionsBySubject(string principalId, string taskId, string reason, string revokedBy) => [];
        public IReadOnlyList<string> RevokeOtherTaskSessions(string taskId, string keepSessionId, string reason, string revokedBy) => [];
    }

    private sealed class RecordingCapabilityCatalog : ICapabilityCatalog
    {
        public List<CapabilityGrant> CreatedGrants { get; } = [];

        public Capability? GetCapability(string capabilityId) => null;
        public List<Capability> ListCapabilities(string? filter = null) => [];
        public CapabilityGrant? GetActiveGrant(string principalId, string taskId, string sessionId, string capabilityId) => null;

        public CapabilityGrant CreateGrant(
            string taskId,
            string sessionId,
            string principalId,
            string capabilityId,
            string scopeOverride,
            int quota,
            DateTime expiresAt)
        {
            var grant = new CapabilityGrant
            {
                GrantId = $"grant_{CreatedGrants.Count + 1}",
                TaskId = taskId,
                SessionId = sessionId,
                PrincipalId = principalId,
                CapabilityId = capabilityId,
                ScopeOverride = scopeOverride,
                RemainingQuota = quota,
                ExpiresAt = expiresAt,
                Status = GrantStatus.Active
            };
            CreatedGrants.Add(grant);
            return grant;
        }

        public bool ConsumeQuota(string grantId) => false;
        public int ExtendSessionGrants(string sessionId, DateTime expiresAt) => 0;
        public int RevokeSessionGrants(string sessionId) => 0;
    }
}
