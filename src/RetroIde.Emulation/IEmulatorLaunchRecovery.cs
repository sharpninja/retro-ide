namespace RetroIde.Emulation;

/// <summary>Lets a binding authoritatively confirm whether its previously launched worker has stopped.</summary>
/// <remarks>TEST-RETRO-002#verify-ac-session-controls. TEST-RETRO-010#ac-test-control-semantics.</remarks>
public interface IEmulatorLaunchRecovery
{
    /// <summary>Reads a worker through the legacy binding recovery contract.</summary>
    /// <remarks>TEST-RETRO-002#verify-ac-session-controls.</remarks>
    ValueTask<bool> IsLaunchStoppedAsync(SessionRequest request, SessionIdentity identity, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    /// <summary>Confirms the exact worker's termination through its recorded authority without changing its state.</summary>
    /// <returns>True only for authoritative evidence of worker termination.</returns>
    /// <remarks>TEST-RETRO-002#verify-ac-session-controls.</remarks>
    ValueTask<bool> IsLaunchStoppedAsync(SessionRequest request, SessionIdentity identity, string? authority, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);
}
