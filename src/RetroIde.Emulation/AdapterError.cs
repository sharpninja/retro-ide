namespace RetroIde.Emulation;

/// <summary>A stable error code, optional operation correlation and relevant current revision.</summary>
/// <remarks>TEST-RETRO-010#ac-test-control-semantics.</remarks>
public sealed record AdapterError(string Code, string Message, Guid? OperationId = null, ulong? CurrentRevision = null)
{
    /// <summary>Gets the current map revision when a mapped inspection precondition failed.</summary>
    public ulong? CurrentMapRevision { get; init; }

    /// <summary>Gets the verified identity of a newly opened worker whose exit could not be confirmed.</summary>
    public SessionIdentity? OutstandingLaunch { get; init; }

    /// <summary>Gets the binding's non-secret authority identifier for the outstanding worker.</summary>
    public string? LaunchRecoveryAuthority { get; init; }
}
