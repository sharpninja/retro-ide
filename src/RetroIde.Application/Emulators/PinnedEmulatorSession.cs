using Microsoft.Extensions.Logging;
using RetroIde.Emulation;

namespace RetroIde.Application.Emulators;

internal sealed class PinnedEmulatorSession : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger _logger;
    private readonly Lazy<Task> _dispose;
    private readonly InstalledEmulatorAdapter? _binding;
    private EmulatorBundleStore.BundleLease? _bundle;

    internal PinnedEmulatorSession(IEmulatorSession session, SessionState initialState,
        EmulatorBundleStore.BundleLease bundle, ILogger logger, InstalledEmulatorAdapter? binding = null)
    {
        _bundle = bundle;
        _logger = logger;
        _binding = binding;
        _dispose = new(DisposeCoreAsync);
        Connection = session;
        InitialState = initialState;
        Control = new(session, initialState, logger, _lifetime.Token);
    }

    internal IEmulatorSession Connection { get; }
    internal SessionState InitialState { get; }
    internal EmulatorSessionControl Control { get; }

    internal AdapterResult<DebuggerPresentationProfile> ReadDebuggerProfile(MachineDescriptor machine)
    {
        if (machine.Session != InitialState.Identity || machine.Version != IMachineDescriptorPort.Capability.Version ||
            !Control.IsCurrentMap(machine.MapRevision))
            return AdapterResult<DebuggerPresentationProfile>.Failure(new(AdapterErrorCodes.Incompatible,
                "The debugger profile request is for a different or older emulator target."));
        if (_bundle is not { } owned || machine.Profile is not { } profile)
            return AdapterResult<DebuggerPresentationProfile>.Failure(new(AdapterErrorCodes.Unavailable,
                "This emulator target has no active debugger profile."));
        try { return owned.Installation.ReadDebuggerProfile(profile); }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(_logger, error, "read pinned debugger profile");
            return AdapterResult<DebuggerPresentationProfile>.Failure(new(AdapterErrorCodes.Incompatible,
                "The pinned bundle's debugger profile could not be verified."));
        }
    }

    internal async ValueTask CloseAndReleaseAsync(Guid operationId, string actor, CancellationToken token)
    {
        try
        {
            var request = new SessionCloseRequest(Connection.Identity, operationId, actor);
            var closed = await Connection.CloseAsync(request, token).ConfigureAwait(false);
            if (!closed.Succeeded)
                _logger.LogWarning("Emulator session close returned {Code}.", closed.Error.Code);
        }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(_logger, error, "close emulator session");
        }
        finally { await DisposeAsync().ConfigureAwait(false); }
    }

    internal async ValueTask<bool> AbortLaunchAndReleaseAsync(Guid operationId, string actor, CancellationToken token)
    {
        try
        {
            return await TryAbortLaunchAsync(Connection, new(InitialState.Identity, operationId, actor),
                allowLegacyClose: true, _logger, token).ConfigureAwait(false);
        }
        finally { await DisposeAsync().ConfigureAwait(false); }
    }

    internal static async ValueTask<bool> TryAbortLaunchAsync(IEmulatorSession connection, SessionCloseRequest request,
        bool allowLegacyClose, ILogger logger, CancellationToken token)
    {
        try
        {
            var closed = connection is IProvisionalEmulatorLaunch provisional
                ? await provisional.AbortLaunchAsync(request, token).ConfigureAwait(false)
                : allowLegacyClose
                    ? await connection.CloseAsync(request, token).ConfigureAwait(false)
                    : null;
            if (closed is { Succeeded: true, Value: { AppliedPolicy: SessionClosePolicy.StopOwnedHost } result } &&
                result.OperationId == request.OperationId)
                return true;
            logger.LogWarning("Could not confirm rollback of emulator launch {OperationId}: {Code}.",
                request.OperationId, closed?.Error?.Code ?? AdapterErrorCodes.UnknownOutcome);
            return false;
        }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(logger, error, "abort provisional emulator launch");
            return false;
        }
    }

    public ValueTask DisposeAsync() => new(_dispose.Value);

    private async Task DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _bundle, null) is not { } owned)
            return;

        using (owned)
        using (_lifetime)
        {
            try { await _lifetime.CancelAsync().ConfigureAwait(false); }
            catch (Exception error) when (RuntimeFailures.CanRecover(error))
            {
                RuntimeFailures.Report(_logger, error, "cancel emulator session subscriptions");
            }
            finally
            {
                try { await Control.DrainSubscriptionsAsync().ConfigureAwait(false); }
                finally
                {
                    try { await ReleaseConnectionAsync(Connection, _logger).ConfigureAwait(false); }
                    finally { ReleaseBinding(_binding, _logger); }
                }
            }
        }
    }

    internal static void ReleaseBinding(InstalledEmulatorAdapter? binding, ILogger logger)
    {
        try { binding?.Dispose(); }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(logger, error, "unload installed emulator binding");
        }
    }

    internal static async ValueTask ReleaseConnectionAsync(IEmulatorSession connection, ILogger logger)
    {
        try { await connection.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(logger, error, "emulator session disposal");
        }
    }
}
