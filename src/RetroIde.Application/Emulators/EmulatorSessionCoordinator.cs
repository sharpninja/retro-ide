using Microsoft.Extensions.Logging;
using RetroIde.Emulation;
using InstalledBundle = RetroIde.Application.Emulators.EmulatorBundleStore.InstalledBundle;
using OpenResult = RetroIde.Emulation.AdapterResult<RetroIde.Application.Emulators.PinnedEmulatorSession>;

namespace RetroIde.Application.Emulators;

internal sealed class EmulatorSessionCoordinator(Func<string, IEmulatorAdapterFactory>? activateBinding, ILogger logger)
{
    internal static async Task<AdapterError?> VerifyTargetAsync(EmulatorBundleStore.BundleLease binding, EmulatorSessionPlan plan,
        CancellationToken token)
    {
        using (binding)
        {
            var installed = binding.Installation;
            if (ResolveTarget(installed, plan.Connection) is null)
                return new(AdapterErrorCodes.InvalidArgument, "The project target does not match the installed emulator bundle.");

            using var adapter = InstalledEmulatorAdapter.Load(installed);
            var negotiated = await NegotiateAsync(adapter, installed, plan.Connection.Mode, token).ConfigureAwait(false);
            return negotiated.Succeeded ? null : negotiated.Error;
        }
    }

    internal static async Task<bool> ConfirmLaunchStoppedAsync(EmulatorBundleStore.BundleLease binding, EmulatorSessionPlan plan,
        SessionIdentity identity, string? authority, CancellationToken token)
    {
        using (binding)
        {
            var installed = binding.Installation;
            if (ResolveTarget(installed, plan.Connection) is not SessionTarget.Launch target || !MatchesIdentity(identity, installed, target))
                return false;
            using var adapter = InstalledEmulatorAdapter.Load(installed);
            var negotiated = await NegotiateAsync(adapter, installed, SessionMode.Launch, token).ConfigureAwait(false);
            if (!negotiated.Succeeded)
                return false;

            var request = new SessionRequest(negotiated.Value, plan.ProfileId, identity.BundleId, identity.BundleVersion, target)
            {
                ProviderSettings = plan.ProviderSettings,
            };
            return await adapter.IsLaunchStoppedAsync(request, identity, authority, token).ConfigureAwait(false);
        }
    }

    internal async Task<OpenResult> OpenAsync(EmulatorBundleStore.BundleLease binding, EmulatorSessionPlan plan,
        Guid operationId, string actor, CancellationToken token)
    {
        EmulatorBundleStore.BundleLease? lease = binding;
        IEmulatorSession? pending = null;
        InstalledEmulatorAdapter? bindingScope = null;
        SessionIdentity? verifiedIdentity = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var installed = lease.Installation;
            var pin = installed.Receipt.Pin;
            var target = ResolveTarget(installed, plan.Connection);
            if (target is null)
                return Failure(AdapterErrorCodes.InvalidArgument, "The project target does not match the installed emulator bundle.");

            var factory = activateBinding is null
                ? bindingScope = InstalledEmulatorAdapter.Load(installed)
                : activateBinding(installed.EntryPoint("binding"));
            var negotiated = await NegotiateAsync(factory, installed, plan.Connection.Mode, token).ConfigureAwait(false);
            if (!negotiated.Succeeded)
                return OpenResult.Failure(negotiated.Error);

            var request = new SessionRequest(negotiated.Value, plan.ProfileId, pin.Bundle, pin.Version, target)
            {
                ProviderSettings = plan.ProviderSettings,
            };
            var opened = await factory.OpenAsync(request, token).ConfigureAwait(false);
            if (!opened.Succeeded)
            {
                var error = opened.Error;
                if (error.OutstandingLaunch is { } outstanding &&
                    (target is not SessionTarget.Launch || !MatchesIdentity(outstanding, installed, target)))
                {
                    logger.LogWarning("Launch {OperationId} returned a recovery identity outside its package.", operationId);
                    return OpenResult.Failure(error with { OutstandingLaunch = null, LaunchRecoveryAuthority = null });
                }
                return OpenResult.Failure(error);
            }

            pending = opened.Value;
            var identity = pending.Identity;
            if (!MatchesIdentity(identity, installed, target))
                return await RejectAsync(new(AdapterErrorCodes.Incompatible,
                    "The binding returned a different emulator instance or package identity.")).ConfigureAwait(false);
            verifiedIdentity = identity;
            var current = await ReadInitialStateAsync(pending, identity, plan.Connection, token).ConfigureAwait(false);
            if (!current.Succeeded)
                return await RejectAsync(current.Error).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            var session = new PinnedEmulatorSession(pending, current.Value, lease, logger, bindingScope);
            pending = null;
            lease = null;
            bindingScope = null;
            return OpenResult.Success(session);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return await RejectAsync(new(AdapterErrorCodes.Cancelled, "Opening the emulator session was cancelled.")).ConfigureAwait(false);
        }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(logger, error, "resolve and open the emulator binding");
            return await RejectAsync(new(AdapterErrorCodes.Failed,
                "The emulator binding could not be opened. Check the application log for details.")).ConfigureAwait(false);
        }
        finally
        {
            using (lease)
            {
                try
                {
                    if (pending is not null)
                        await PinnedEmulatorSession.ReleaseConnectionAsync(pending, logger).ConfigureAwait(false);
                }
                finally { PinnedEmulatorSession.ReleaseBinding(bindingScope, logger); }
            }
        }

        async Task<OpenResult> RejectAsync(AdapterError error)
        {
            if (pending is not { } session || plan.Connection is not EmulatorConnection.Launch)
                return OpenResult.Failure(error);

            if (verifiedIdentity is { } identity)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                if (await PinnedEmulatorSession.TryAbortLaunchAsync(session, new(identity, operationId, actor),
                    allowLegacyClose: false, logger, deadline.Token).ConfigureAwait(false))
                    return OpenResult.Failure(error);
            }
            else
            {
                logger.LogWarning("The emulator launch {OperationId} did not return a verifiable worker identity.", operationId);
            }

            return OpenResult.Failure(new(AdapterErrorCodes.UnknownOutcome,
                "The emulator session could not be verified and its worker exit could not be confirmed.", operationId)
            {
                OutstandingLaunch = verifiedIdentity,
                LaunchRecoveryAuthority = verifiedIdentity is not null ? session.LaunchRecoveryAuthority : null,
            });
        }
    }

    private static async Task<AdapterResult<Version>> NegotiateAsync(IEmulatorAdapterFactory factory, InstalledBundle installed,
        SessionMode mode, CancellationToken token)
    {
        var described = await factory.DescribeAsync(token).ConfigureAwait(false);
        return described.Succeeded
            ? AdapterContract.Negotiate(installed.Manifest.AdapterId, installed.Manifest.AdapterApi,
                [AdapterContract.CurrentVersion], described.Value, mode)
            : AdapterResult<Version>.Failure(described.Error);
    }

    private static SessionTarget? ResolveTarget(InstalledBundle installed, EmulatorConnection connection) => connection switch
    {
        EmulatorConnection.Launch launch when Enum.IsDefined(launch.Policy) &&
            !string.Equals(launch.EntryPoint, "binding", StringComparison.Ordinal) &&
            installed.Manifest.Targets[installed.Receipt.RuntimeIdentifier].EntryPoints.ContainsKey(launch.EntryPoint) =>
            new SessionTarget.Launch(installed.EntryPoint(launch.EntryPoint), launch.Policy) { Arguments = launch.Arguments },
        EmulatorConnection.Attach attach when !string.IsNullOrWhiteSpace(attach.EndpointReference) =>
            new SessionTarget.Attach(attach.EndpointReference, attach.ExpectedInstance),
        _ => null,
    };

    private static bool MatchesIdentity(SessionIdentity identity, InstalledBundle installed, SessionTarget target) =>
        identity.InstanceId != Guid.Empty &&
        string.Equals(identity.AdapterId, installed.Manifest.AdapterId, StringComparison.Ordinal) &&
        string.Equals(identity.BundleId, installed.Receipt.Pin.Bundle, StringComparison.Ordinal) &&
        string.Equals(identity.BundleVersion, installed.Receipt.Pin.Version, StringComparison.Ordinal) &&
        (target is not SessionTarget.Attach { ExpectedInstance: { } expected } || identity == expected);

    private static async Task<AdapterResult<SessionState>> ReadInitialStateAsync(IEmulatorSession session,
        SessionIdentity identity, EmulatorConnection connection, CancellationToken token)
    {
        var current = await session.GetStateAsync(token).ConfigureAwait(false);
        if (!current.Succeeded)
            return current;

        var state = current.Value;
        var inspectRecordedFault = connection is EmulatorConnection.Attach && state.Lifecycle == SessionLifecycle.Faulted &&
            state.Execution == ExecutionStatus.Stopped && state.Capabilities.Items.IsDefaultOrEmpty;
        return state.Identity == identity && state.Cursor.Session == identity &&
            (state.Lifecycle == SessionLifecycle.Connected || inspectRecordedFault) &&
            state.ClosePolicy == connection.ClosePolicy && !state.Capabilities.Items.IsDefault
            ? current : AdapterResult<SessionState>.Failure(new(AdapterErrorCodes.Incompatible,
                "The emulator session returned inconsistent state or close policy."));
    }

    private static OpenResult Failure(string code, string message) => OpenResult.Failure(new(code, message));
}
