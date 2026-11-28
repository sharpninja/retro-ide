namespace RetroIde.Emulation;

/// <summary>Lets a binding roll back a newly created worker before the caller adopts the session.</summary>
/// <remarks>TEST-RETRO-010#ac-test-control-semantics; TEST-RETRO-002#verify-ac-session-controls.</remarks>
public interface IProvisionalEmulatorLaunch
{
    /// <summary>Stops the worker created by this connection and confirms its disposition. An attached connection cannot use this operation.</summary>
    ValueTask<AdapterResult<SessionCloseResult>> AbortLaunchAsync(SessionCloseRequest request, CancellationToken cancellationToken);
}
