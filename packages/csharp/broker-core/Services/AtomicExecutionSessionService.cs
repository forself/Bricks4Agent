using System.Text.Json;
using BrokerCore.Models;

namespace BrokerCore.Services;

public sealed class AtomicExecutionSessionService : IAtomicExecutionSessionService
{
    private const string AtomicExecutorRoleId = "atomic-executor";
    private readonly ISessionService _sessionService;
    private readonly ICapabilityCatalog _capabilityCatalog;
    private readonly IRevocationService _revocationService;

    public AtomicExecutionSessionService(ISessionService sessionService, ICapabilityCatalog capabilityCatalog, IRevocationService revocationService)
    {
        _sessionService = sessionService;
        _capabilityCatalog = capabilityCatalog;
        _revocationService = revocationService;
    }

    public AtomicExecutionSessionResult CreateSession(AtomicExecutionSessionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var session = _sessionService.RegisterSession(
            request.TaskId,
            request.PrincipalId,
            AtomicExecutorRoleId,
            tokenJti: IdGen.New("jti"),
            currentEpoch: _revocationService.GetCurrentEpoch(),
            encryptedSessionKey: string.Empty);

        var scopeOverride = JsonSerializer.Serialize(new
        {
            workspace_root = request.Scope.Root,
            source_channel = request.Scope.Channel,
            source_user_id = request.Scope.UserId
        });

        var grants = request.CapabilityIds
            .Where(capabilityId => !string.IsNullOrWhiteSpace(capabilityId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(capabilityId => _capabilityCatalog.CreateGrant(
                request.TaskId,
                session.SessionId,
                request.PrincipalId,
                capabilityId,
                scopeOverride,
                quota: -1,
                expiresAt: DateTime.UtcNow.AddHours(1)))
            .ToList();

        return new AtomicExecutionSessionResult
        {
            Session = session,
            Grants = grants
        };
    }
}
