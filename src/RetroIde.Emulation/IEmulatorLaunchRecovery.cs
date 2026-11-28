namespace RetroIde.Emulation;

/// <summary>Lets a binding authoritatively confirm whether its previously launched worker has stopped.</summary>
public interface IEmulatorLaunchRecovery
{
    /// <summary>Reads the exact worker through the original target authority without changing its state.</summary>
    /// <returns>True only when the authority confirms the worker is stopped.</returns>
    ValueTask<bool> IsLaunchStoppedAsync(SessionRequest request, SessionIdentity identity, CancellationToken cancellationToken);
}
