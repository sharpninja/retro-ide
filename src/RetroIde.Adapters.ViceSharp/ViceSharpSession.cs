using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using RetroIde.Adapters.ViceSharp.Protocol;
using RetroIde.Emulation;

namespace RetroIde.Adapters.ViceSharp;

internal sealed partial class ViceSharpSession : IEmulatorSession, IMemoryPort, IRegisterPort, ITimingPort
{
    private readonly ViceSharpClient _client;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _reads = new(1, 1);
    private readonly bool _registers;
    private readonly bool _memory;
    private SessionState _state;
    private long _clockHz;
    private bool _closed;

    internal ViceSharpSession(SessionIdentity identity, ViceSharpClient client, EmulatorStatusDto status, bool registers, bool memory)
    {
        Identity = identity;
        _client = client;
        _registers = registers;
        _memory = memory;
        _clockHz = status.NominalClockHz;
        var seed = checked((ulong)Stopwatch.GetTimestamp());
        var lifecycle = Lifecycle(status);
        _state = new(identity, lifecycle, Execution(status), seed, SessionClosePolicy.Detach,
            new(seed, lifecycle == SessionLifecycle.Connected ? Capabilities() : []), new(identity, seed))
        {
            FaultDiagnostic = FaultDiagnostic(lifecycle),
        };
    }

    public SessionIdentity Identity { get; }

    public async ValueTask<AdapterResult<SessionState>> GetStateAsync(CancellationToken cancellationToken)
    {
        await _reads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Snapshot.Lifecycle == SessionLifecycle.Closed)
                return AdapterResult<SessionState>.Success(Snapshot);
            var status = await _client.ReadStatusAsync(cancellationToken).ConfigureAwait(false);
            return AdapterResult<SessionState>.Success(Update(status));
        }
        catch (Exception error) when (ViceSharpAdapterFactory.CanMap(error))
        {
            return AdapterResult<SessionState>.Failure(ReportError(error, cancellationToken));
        }
        finally { _reads.Release(); }
    }

    public async IAsyncEnumerable<SessionEvent> ReadEventsAsync(EventCursor? after,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (after is not null && after.Session != Identity)
            throw new ArgumentException("The event cursor belongs to another ViceSharp instance.", nameof(after));
        var cursor = after?.Sequence ?? Snapshot.Cursor.Sequence;
        while (!cancellationToken.IsCancellationRequested)
        {
            _ = await GetStateAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var current = Snapshot;
            if (cursor != current.Cursor.Sequence)
            {
                if (cursor == current.Cursor.Sequence - 1)
                    yield return new SessionStateChanged(current);
                else
                    yield return new SessionEventGap(current.Cursor, current.StateRevision);
                cursor = current.Cursor.Sequence;
            }
            if (current.Lifecycle is not SessionLifecycle.Connected)
                yield break;
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
    }

    public bool TryGetPort<TPort>(CapabilityId capability, [NotNullWhen(true)] out TPort? port) where TPort : class, IEmulatorPort
    {
        port = Snapshot.Capabilities.Items.Any(item => item.Id == capability) &&
            (capability == IMemoryPort.Capability || capability == IRegisterPort.Capability || capability == ITimingPort.Capability)
            ? this as TPort : null;
        return port is not null;
    }

    public async ValueTask<AdapterResult<SessionCloseResult>> CloseAsync(SessionCloseRequest request, CancellationToken cancellationToken)
    {
        if (request.Session != Identity)
            return AdapterResult<SessionCloseResult>.Failure(new(AdapterErrorCodes.Incompatible, "Close refers to another ViceSharp instance."));
        cancellationToken.ThrowIfCancellationRequested();
        await DisposeAsync().ConfigureAwait(false);
        return AdapterResult<SessionCloseResult>.Success(new(request.OperationId, SessionClosePolicy.Detach));
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_closed)
                return ValueTask.CompletedTask;
            _closed = true;
            SetState(SessionLifecycle.Closed, ExecutionStatus.Unknown, capabilityChanged: true);
        }
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private SessionState Snapshot { get { lock (_gate) return _state; } }

    private SessionState Update(EmulatorStatusDto status)
    {
        lock (_gate)
        {
            if (_closed)
                return _state;
            var capabilityChanged = (_clockHz > 0) != (status.NominalClockHz > 0);
            var clockChanged = _clockHz != status.NominalClockHz;
            _clockHz = status.NominalClockHz;
            SetState(Lifecycle(status), Execution(status), capabilityChanged || clockChanged);
            return _state;
        }
    }

    private void SetState(SessionLifecycle lifecycle, ExecutionStatus execution, bool capabilityChanged)
    {
        if (_state.Lifecycle == lifecycle && _state.Execution == execution && !capabilityChanged)
            return;
        var revision = checked(_state.StateRevision + 1);
        var capabilities = capabilityChanged || _state.Lifecycle != lifecycle
            ? new CapabilitySnapshot(revision, lifecycle == SessionLifecycle.Connected ? Capabilities() : [])
            : _state.Capabilities;
        _state = _state with { Lifecycle = lifecycle, Execution = execution, StateRevision = revision,
            Capabilities = capabilities, Cursor = new EventCursor(Identity, revision), FaultDiagnostic = FaultDiagnostic(lifecycle) };
    }

    private AdapterError ReportError(Exception error, CancellationToken token)
    {
        var mapped = ViceSharpAdapterFactory.Map(error, token);
        if (mapped.Code is AdapterErrorCodes.Disconnected or AdapterErrorCodes.Unavailable or AdapterErrorCodes.PermissionDenied)
        {
            lock (_gate)
            {
                if (!_closed && _state.Lifecycle != SessionLifecycle.Faulted)
                    SetState(SessionLifecycle.Disconnected, ExecutionStatus.Unknown, capabilityChanged: false);
            }
        }
        return mapped;
    }

    private ImmutableArray<CapabilityDescriptor> Capabilities()
    {
        var items = ImmutableArray.CreateBuilder<CapabilityDescriptor>();
        var limits = ImmutableDictionary<string, ulong>.Empty;
        if (_memory)
            items.Add(new(IMemoryPort.Capability, "main", [IMemoryPort.InspectRaw],
                limits.Add("max-read-bytes", MaximumMemoryRead).Add("address-bits", 16)));
        if (_registers)
            items.Add(new(IRegisterPort.Capability, "cpu", [IRegisterPort.Read], limits));
        if (_clockHz > 0)
            items.Add(new(ITimingPort.Capability, "cpu", [ITimingPort.Observe], limits.Add("reference-hz", (ulong)_clockHz)));
        return items.ToImmutable();
    }

    private static SessionLifecycle Lifecycle(EmulatorStatusDto status) =>
        status.RunState == EmulatorRunState.Faulted ? SessionLifecycle.Faulted : SessionLifecycle.Connected;

    private static string? FaultDiagnostic(SessionLifecycle lifecycle) =>
        lifecycle == SessionLifecycle.Faulted ? "ViceSharp stopped the guest after an execution fault." : null;

    private static ExecutionStatus Execution(EmulatorStatusDto status) => status.RunState switch
    {
        EmulatorRunState.Running => ExecutionStatus.Running,
        EmulatorRunState.Paused => ExecutionStatus.Paused,
        EmulatorRunState.Stopped or EmulatorRunState.Faulted => ExecutionStatus.Stopped,
        _ => ExecutionStatus.Unknown
    };
}
