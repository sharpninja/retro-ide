namespace RetroIde.Emulation;

/// <summary>Lets a binding authoritatively confirm whether its previously launched worker has stopped.</summary>
/// <remarks>TEST-RETRO-002#verify-ac-session-controls. TEST-RETRO-010#ac-test-control-semantics.</remarks>
public interface IEmulatorLaunchRecovery
{
    /// <summary>Reads the exact worker through the original target authority without changing its state.</summary>
    /// <returns>True only when the authority confirms the worker is stopped.</returns>
    /// <remarks>TEST-RETRO-002#verify-ac-session-controls.</remarks>
    ValueTask<bool> IsLaunchStoppedAsync(SessionRequest request, SessionIdentity identity, CancellationToken cancellationToken);
}
