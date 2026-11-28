using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using RetroIde.Emulation;

namespace RetroIde.Adapters.Vice;

internal sealed partial class ViceSession : IEmulatorSession, IProvisionalEmulatorLaunch, IMemoryPort, IRegisterPort
{
    private readonly Process _process;
    private readonly FileStream _lease;
    private readonly ViceMonitor _monitor;
    private readonly ViceInspection _inspection;
    private readonly SessionClosePolicy _policy;
    private readonly bool _createdWorker;
    private readonly Lock _gate = new();
    private readonly Queue<SessionState> _history = new();
    private TaskCompletionSource _changed = NewSignal();
    private SessionState _state;
    private int _closed;

    internal ViceSession(SessionIdentity identity, SessionClosePolicy policy, Process process, ViceMonitor monitor,
        ViceInspection inspection, FileStream lease, bool createdWorker)
    {
        Identity = identity;
        _policy = policy;
        _createdWorker = createdWorker;
        _process = process;
        _monitor = monitor;
        _inspection = inspection;
        _lease = lease;
        var seed = checked((ulong)Stopwatch.GetTimestamp());
        _state = new(identity, SessionLifecycle.Connected, monitor.Execution, seed, policy,
            new(seed, Capabilities(monitor.Execution)), new(identity, seed));
        _monitor.Changed += MonitorChanged;
        Refresh();
    }

    public SessionIdentity Identity { get; }

    public ValueTask<AdapterResult<SessionState>> GetStateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return ValueTask.FromResult(AdapterResult<SessionState>.Success(_state));
    }

    public async IAsyncEnumerable<SessionEvent> ReadEventsAsync(EventCursor? after,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (after is not null && after.Session != Identity)
            throw new ArgumentException("The event cursor belongs to another VICE instance.", nameof(after));
        var cursor = after?.Sequence;
        while (!cancellationToken.IsCancellationRequested)
        {
            SessionState[] values;
            SessionState current;
            Task wait;
            lock (_gate)
            {
                current = _state;
                cursor ??= current.Cursor.Sequence;
                var oldest = _history.TryPeek(out var first) ? first.Cursor.Sequence - 1 : current.Cursor.Sequence;
                values = cursor >= oldest && cursor <= current.Cursor.Sequence
                    ? _history.Where(value => value.Cursor.Sequence > cursor).ToArray() : [];
                wait = _changed.Task;
            }
            if (values.Length == 0 && cursor != current.Cursor.Sequence)
            {
                yield return new SessionEventGap(current.Cursor, current.StateRevision);
                yield break;
            }
            foreach (var value in values)
            {
                cursor = value.Cursor.Sequence;
                yield return new SessionStateChanged(value);
            }
            if (current.Lifecycle is not SessionLifecycle.Connected)
                yield break;
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public bool TryGetPort<TPort>(CapabilityId capability, [NotNullWhen(true)] out TPort? port)
        where TPort : class, IEmulatorPort
    {
        lock (_gate)
            port = _state.Capabilities.Items.Any(item => item.Id == capability) &&
                (capability == IMemoryPort.Capability || capability == IRegisterPort.Capability) ? this as TPort : null;
        return port is not null;
    }

    public async ValueTask<AdapterResult<SessionCloseResult>> CloseAsync(SessionCloseRequest request, CancellationToken cancellationToken)
    {
        if (request.Session != Identity)
            return AdapterResult<SessionCloseResult>.Failure(new(AdapterErrorCodes.Incompatible, "Close refers to another VICE instance."));
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await DisposeAsync().ConfigureAwait(false);
            return AdapterResult<SessionCloseResult>.Success(new(request.OperationId, _policy));
        }
        catch (Exception error) when (ViceAdapterFactory.CanMap(error))
        {
            return AdapterResult<SessionCloseResult>.Failure(ViceAdapterFactory.Map(error, cancellationToken));
        }
    }

    public async ValueTask<AdapterResult<SessionCloseResult>> AbortLaunchAsync(SessionCloseRequest request, CancellationToken cancellationToken)
    {
        if (request.Session != Identity || !_createdWorker)
            return AdapterResult<SessionCloseResult>.Failure(new(AdapterErrorCodes.Incompatible, "This connection did not create the requested VICE worker."));
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await ViceWorker.StopAsync(_process).ConfigureAwait(false);
            return AdapterResult<SessionCloseResult>.Success(new(request.OperationId, SessionClosePolicy.StopOwnedHost));
        }
        catch (Exception error) when (ViceAdapterFactory.CanMap(error))
        {
            return AdapterResult<SessionCloseResult>.Failure(ViceAdapterFactory.Map(error, cancellationToken));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        _monitor.Changed -= MonitorChanged;
        Refresh();
        try
        {
            if (_policy == SessionClosePolicy.Detach && _monitor.Connected && _monitor.Execution == ExecutionStatus.Paused)
                _ = await _monitor.ExchangeAsync(0xaa, ReadOnlyMemory<byte>.Empty, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await _monitor.DisposeAsync().ConfigureAwait(false);
                if (_policy == SessionClosePolicy.StopOwnedHost)
                    await ViceWorker.StopAsync(_process).ConfigureAwait(false);
            }
            finally
            {
                _process.Dispose();
                await _lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void MonitorChanged(object? sender, EventArgs args) => Refresh();

    private void Refresh()
    {
        lock (_gate)
        {
            var lifecycle = Volatile.Read(ref _closed) != 0 ? SessionLifecycle.Closed
                : _monitor.Connected ? SessionLifecycle.Connected : SessionLifecycle.Disconnected;
            var execution = lifecycle == SessionLifecycle.Connected ? _monitor.Execution : ExecutionStatus.Unknown;
            if (lifecycle == _state.Lifecycle && execution == _state.Execution)
                return;

            var revision = checked(_state.StateRevision + 1);
            _state = _state with { Lifecycle = lifecycle, Execution = execution, StateRevision = revision,
                Cursor = new EventCursor(Identity, revision), Capabilities = new CapabilitySnapshot(revision, Capabilities(execution)) };
            _history.Enqueue(_state);
            if (_history.Count > 64)
                _history.Dequeue();
            _changed.TrySetResult();
            _changed = NewSignal();
        }
    }

    private ImmutableArray<CapabilityDescriptor> Capabilities(ExecutionStatus execution)
    {
        if (execution != ExecutionStatus.Paused)
            return [];
        var items = ImmutableArray.CreateBuilder<CapabilityDescriptor>();
        var emptyLimits = ImmutableDictionary<string, ulong>.Empty;
        if (_inspection.CpuBank is not null)
            items.Add(new(IMemoryPort.Capability, "main", [IMemoryPort.InspectRaw],
                emptyLimits.Add("max-read-bytes", MaximumMemoryRead).Add("address-bits", 16)));
        if (_inspection.Registers.Count != 0)
            items.Add(new(IRegisterPort.Capability, "cpu", [IRegisterPort.Read], emptyLimits));
        return items.ToImmutable();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
