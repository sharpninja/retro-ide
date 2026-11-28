using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RetroIde.Emulation;

namespace RetroIde.Testing;

/// <summary>Exercise the installed binding and session contracts during a controlled debug launch.</summary>
public sealed class LaunchAdapterFixture : IEmulatorAdapterFactory, IEmulatorLaunchRecovery
{
    /// <summary>The adapter identity declared by the launch fixture manifest and preset.</summary>
    public const string AdapterId = "retro-launch-fixture";

    /// <inheritdoc />
    public ValueTask<AdapterResult<AdapterDescriptor>> DescribeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(AdapterResult<AdapterDescriptor>.Success(
            new(AdapterId, [AdapterContract.CurrentVersion], [SessionMode.Launch], ["fixture-machine"])));
    }

    /// <inheritdoc />
    public async ValueTask<AdapterResult<IEmulatorSession>> OpenAsync(SessionRequest request, CancellationToken cancellationToken)
    {
        if (request.Target is not SessionTarget.Launch launch || !File.Exists(launch.ExecutablePath) ||
            FindProject(request) is not { } directory)
            return AdapterResult<IEmulatorSession>.Failure(new(AdapterErrorCodes.InvalidArgument, "Launch fixture settings are incomplete."));

        if (!File.Exists(Path.Combine(directory, "build-complete")))
            return AdapterResult<IEmulatorSession>.Failure(new(AdapterErrorCodes.Failed, "The fixture cannot start before the build completes."));

        var identity = new SessionIdentity(AdapterId, request.BundleId, request.BundleVersion, Guid.NewGuid());
        var state = new SessionState(identity, SessionLifecycle.Connected, ExecutionStatus.Paused, 1, launch.ClosePolicy,
            new CapabilitySnapshot(1, []), new EventCursor(identity, 1));
        await File.WriteAllTextAsync(Path.Combine(directory, "adapter-started"), request.TargetProfileId, cancellationToken).ConfigureAwait(false);
        if (File.Exists(Path.Combine(directory, "hold-adapter")))
        {
            var resume = Path.Combine(directory, "resume-adapter");
            while (!File.Exists(resume))
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }

        return AdapterResult<IEmulatorSession>.Success(new FixtureSession(state, directory));
    }

    /// <inheritdoc />
    public async ValueTask<bool> IsLaunchStoppedAsync(SessionRequest request, SessionIdentity identity, string? authority, CancellationToken cancellationToken)
    {
        if (FindProject(request) is not { } directory || !string.Equals(directory, authority, StringComparison.Ordinal))
            return false;
        var state = Path.Combine(directory, "confirmed-worker-stop");
        return File.Exists(state) && string.Equals(
            await File.ReadAllTextAsync(state, cancellationToken).ConfigureAwait(false), identity.InstanceId.ToString("D"), StringComparison.Ordinal);
    }

    private static string? FindProject(SessionRequest request) =>
        request.ProviderSettings is { ValueKind: JsonValueKind.Object } provider &&
        provider.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object &&
        settings.TryGetProperty("projectRoot", out var root) && root.ValueKind == JsonValueKind.String &&
        root.GetString() is { } directory && Path.IsPathFullyQualified(directory) ? directory : null;

    private sealed class FixtureSession(SessionState state, string directory) : IEmulatorSession
    {
        private SessionState _state = state;

        public SessionIdentity Identity => _state.Identity;

        public string? LaunchRecoveryAuthority => directory;

        public async ValueTask<AdapterResult<SessionState>> GetStateAsync(CancellationToken cancellationToken)
        {
            if (File.Exists(Path.Combine(directory, "hold-initial-state")))
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "adapter-initial-state"), Identity.InstanceId.ToString("D"),
                    cancellationToken).ConfigureAwait(false);
                await WaitForSignalAsync("resume-initial-state", cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return AdapterResult<SessionState>.Success(_state);
        }

        public async IAsyncEnumerable<SessionEvent> ReadEventsAsync(EventCursor? after,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var watcher = Path.Combine(directory, "watch-adapter");
            if (!File.Exists(watcher))
                yield break;
            var fault = string.Equals(await File.ReadAllTextAsync(watcher, cancellationToken).ConfigureAwait(false), "fault", StringComparison.Ordinal);
            if (fault)
            {
                await WaitForSignalAsync("adapter-events-unavailable", cancellationToken).ConfigureAwait(false);
                yield return new SessionEventStreamStatus(_state.Cursor, _state.StateRevision, Available: false);
                await WaitForSignalAsync("adapter-events-recovered", cancellationToken).ConfigureAwait(false);
                yield return new SessionEventStreamStatus(_state.Cursor, _state.StateRevision, Available: true);
            }
            await WaitForSignalAsync("adapter-control-lost", cancellationToken).ConfigureAwait(false);
            _state = _state with
            {
                Lifecycle = fault ? SessionLifecycle.Faulted : SessionLifecycle.Disconnected,
                Execution = fault ? ExecutionStatus.Stopped : ExecutionStatus.Unknown,
                StateRevision = 2,
                Cursor = new(Identity, 2),
            };
            if (after is null || after.Sequence < _state.Cursor.Sequence)
                yield return new SessionStateChanged(_state);
        }

        private async Task WaitForSignalAsync(string name, CancellationToken token)
        {
            var path = Path.Combine(directory, name);
            while (!File.Exists(path))
                await Task.Delay(25, token).ConfigureAwait(false);
        }

        public bool TryGetPort<TPort>(CapabilityId capability, [NotNullWhen(true)] out TPort? port)
            where TPort : class, IEmulatorPort
        {
            port = null;
            return false;
        }

        public async ValueTask<AdapterResult<SessionCloseResult>> CloseAsync(SessionCloseRequest request, CancellationToken cancellationToken)
        {
            if (request.Session != Identity)
                return AdapterResult<SessionCloseResult>.Failure(new(AdapterErrorCodes.Incompatible, "The close request targets another session."));
            await File.WriteAllTextAsync(Path.Combine(directory, "adapter-closed"), request.ActorId, cancellationToken).ConfigureAwait(false);
            return AdapterResult<SessionCloseResult>.Success(new(request.OperationId, _state.ClosePolicy));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
