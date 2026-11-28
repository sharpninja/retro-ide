using System.Diagnostics.CodeAnalysis;
using RetroIde.Adapters.Vice;
using RetroIde.Emulation;

namespace RetroIde.ViceOpenFixture;

/// <summary>Coordinates an opening race after the production VICE binding has read its native session.</summary>
public sealed class HeldViceAdapterFactory : IEmulatorAdapterFactory
{
    private readonly ViceAdapterFactory _vice = new();

    /// <inheritdoc />
    public ValueTask<AdapterResult<AdapterDescriptor>> DescribeAsync(CancellationToken cancellationToken) =>
        _vice.DescribeAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<AdapterResult<IEmulatorSession>> OpenAsync(SessionRequest request, CancellationToken cancellationToken)
    {
        var opened = await _vice.OpenAsync(request, cancellationToken).ConfigureAwait(false);
        var gate = Environment.GetEnvironmentVariable("RETROIDE_VICE_FIXTURE_OPEN_GATE");
        if (!opened.Succeeded || string.IsNullOrEmpty(gate))
            return opened;
        return AdapterResult<IEmulatorSession>.Success(new HeldSession(opened.Value, gate));
    }

    private sealed class HeldSession(IEmulatorSession real, string gate) : IEmulatorSession, IProvisionalEmulatorLaunch
    {
        private int _held;
        public SessionIdentity Identity => real.Identity;

        public async ValueTask<AdapterResult<SessionState>> GetStateAsync(CancellationToken cancellationToken)
        {
            var state = await real.GetStateAsync(cancellationToken).ConfigureAwait(false);
            var control = Path.Combine(gate, "armed.txt");
            if (!state.Succeeded || Interlocked.Exchange(ref _held, 1) != 0 || !File.Exists(control))
                return state;

            var nonce = await File.ReadAllTextAsync(control, cancellationToken).ConfigureAwait(false);
            var ready = Path.Combine(gate, "observed.txt");
            var jiffies = state.Value.Execution == ExecutionStatus.Paused
                ? await ReadJiffiesAsync(state.Value, cancellationToken).ConfigureAwait(false) : "-";
            await File.WriteAllTextAsync(ready + ".pending", $"{nonce} {Identity.InstanceId:D} {jiffies}", cancellationToken).ConfigureAwait(false);
            File.Move(ready + ".pending", ready, overwrite: true);
            var release = Path.Combine(gate, "release.txt");
            while (!File.Exists(release) || !string.Equals(await File.ReadAllTextAsync(release, cancellationToken).ConfigureAwait(false), nonce, StringComparison.Ordinal))
                await Task.Delay(15, cancellationToken).ConfigureAwait(false);
            return state;
        }

        private async Task<string> ReadJiffiesAsync(SessionState state, CancellationToken token)
        {
            if (!real.TryGetPort<IMemoryPort>(IMemoryPort.Capability, out var memory))
                throw new InvalidOperationException("The paused VICE fixture could not inspect the C64 jiffy clock.");
            var scope = new SessionOperation(state.Identity, Guid.NewGuid(), "vice-stale-open-fixture", state.StateRevision);
            var result = await memory.ReadAsync(new(scope, new("main", 0xa0), 3), token).ConfigureAwait(false);
            return result.Succeeded && result.Value.Data.Length == 3
                ? Convert.ToHexString(result.Value.Data.AsSpan()) : throw new InvalidOperationException("The C64 jiffy clock was unavailable.");
        }

        public IAsyncEnumerable<SessionEvent> ReadEventsAsync(EventCursor? after, CancellationToken cancellationToken) =>
            real.ReadEventsAsync(after, cancellationToken);

        public bool TryGetPort<TPort>(CapabilityId capability, [NotNullWhen(true)] out TPort? port) where TPort : class, IEmulatorPort =>
            real.TryGetPort(capability, out port);

        public ValueTask<AdapterResult<SessionCloseResult>> CloseAsync(SessionCloseRequest request, CancellationToken cancellationToken) =>
            real.CloseAsync(request, cancellationToken);

        public ValueTask<AdapterResult<SessionCloseResult>> AbortLaunchAsync(SessionCloseRequest request, CancellationToken cancellationToken) =>
            ((IProvisionalEmulatorLaunch)real).AbortLaunchAsync(request, cancellationToken);

        public ValueTask DisposeAsync() => real.DisposeAsync();
    }
}
