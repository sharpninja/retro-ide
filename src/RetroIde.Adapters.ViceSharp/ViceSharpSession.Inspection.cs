using System.Collections.Immutable;
using RetroIde.Adapters.ViceSharp.Protocol;
using RetroIde.Emulation;

namespace RetroIde.Adapters.ViceSharp;

internal sealed partial class ViceSharpSession
{
    private const int MaximumMemoryRead = 4096;
    private static readonly string[] RegisterNames = ["a", "x", "y", "s", "p", "pc"];

    public ValueTask<AdapterResult<MemoryBlock>> ReadAsync(MemoryReadRequest request, CancellationToken cancellationToken)
    {
        var address = request.Address;
        if (address.MapRevision is not null)
            return ValueTask.FromResult(Failure<MemoryBlock>(request.Scope, AdapterErrorCodes.Unsupported, "ViceSharp exposes raw CPU memory."));
        if (!string.Equals(address.SpaceId, "main", StringComparison.Ordinal) || address.CpuId is not null ||
            address.MappingId is not null || request.ByteCount is < 1 or > MaximumMemoryRead ||
            address.Offset > (ulong)(65536 - request.ByteCount))
            return ValueTask.FromResult(Failure<MemoryBlock>(request.Scope, AdapterErrorCodes.InvalidArgument, "The ViceSharp memory range is invalid."));

        return InspectAsync<MemoryBlock>(request.Scope, IMemoryPort.Capability, async (revision, token) =>
        {
            var reply = await _client.ReadMemoryAsync((uint)address.Offset, (uint)request.ByteCount, token).ConfigureAwait(false);
            return (new MemoryBlock(request.Scope, address, revision, ImmutableArray.Create(reply.Data.ToByteArray())), reply.EmulatorStatus);
        }, cancellationToken);
    }

    public ValueTask<AdapterResult<IRegisterPort.Snapshot>> ReadAsync(ScopedQuery<IRegisterPort.Selection> request,
        CancellationToken cancellationToken)
    {
        var ids = request.Payload.RegisterIds;
        if (!string.Equals(request.Payload.CpuId, "cpu", StringComparison.Ordinal) ||
            (!ids.IsDefaultOrEmpty && (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
                ids.Any(id => !RegisterNames.Contains(id, StringComparer.Ordinal)))))
            return ValueTask.FromResult(Failure<IRegisterPort.Snapshot>(request.Scope, AdapterErrorCodes.InvalidArgument,
                "Select distinct registers of the main ViceSharp CPU."));
        return InspectAsync<IRegisterPort.Snapshot>(request.Scope, IRegisterPort.Capability, async (revision, token) =>
        {
            var reply = await _client.ReadRegistersAsync(token).ConfigureAwait(false);
            var registers = Values(reply.Registers);
            if (!ids.IsDefaultOrEmpty)
                registers = ids.Select(id => registers.Single(item => string.Equals(item.Id, id, StringComparison.Ordinal))).ToImmutableArray();
            return (new IRegisterPort.Snapshot("cpu", revision, registers), reply.EmulatorStatus);
        }, cancellationToken);
    }

    public ValueTask<AdapterResult<ITimingPort.Observation>> ObserveAsync(ScopedQuery<ITimingPort.Clock> request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Payload.Id, "cpu", StringComparison.Ordinal))
            return ValueTask.FromResult(Failure<ITimingPort.Observation>(request.Scope, AdapterErrorCodes.InvalidArgument, "Use the main ViceSharp CPU clock."));
        return InspectAsync<ITimingPort.Observation>(request.Scope, ITimingPort.Capability, async (_, token) =>
        {
            var status = await _client.ReadStatusAsync(token).ConfigureAwait(false);
            if (status.Cycle < 0 || status.NominalClockHz <= 0)
                throw new InvalidDataException("ViceSharp did not return a usable CPU clock sample.");
            decimal? speed = status.EffectiveClockPercent is > 0 and < 100000
                ? (decimal)status.EffectiveClockPercent / 100 : null;
            var sample = new MediaTimestamp("cpu", (ulong)status.Cycle, (ulong)status.NominalClockHz);
            return (new ITimingPort.Observation(request.Payload, sample, (ulong)status.Cycle, Phase: null, speed), status);
        }, cancellationToken);
    }

    public ValueTask<AdapterResult<MutationReceipt>> WriteAsync(MutationRequest<IRegisterPort.Update> request,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(Failure<MutationReceipt>(request.Scope, AdapterErrorCodes.Unsupported, "This binding advertises register reads."));

    public ValueTask<AdapterResult<MutationReceipt>> SetThrottleAsync(MutationRequest<ITimingPort.Throttle> request,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(Failure<MutationReceipt>(request.Scope, AdapterErrorCodes.Unsupported, "This binding advertises timing observation."));

    private async ValueTask<AdapterResult<T>> InspectAsync<T>(SessionOperation scope, CapabilityId capability,
        Func<ulong, CancellationToken, Task<(T Value, EmulatorStatusDto Status)>> inspect, CancellationToken token) where T : class
    {
        await _reads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var initial = Snapshot;
            if (scope.Session != Identity)
                return Failure<T>(scope, AdapterErrorCodes.Incompatible, "The request belongs to another ViceSharp instance.");
            if (scope.OperationId == Guid.Empty || string.IsNullOrWhiteSpace(scope.ActorId))
                return Failure<T>(scope, AdapterErrorCodes.PermissionDenied, "The ViceSharp request has no actor or operation identity.");
            if (initial.Lifecycle != SessionLifecycle.Connected)
                return Failure<T>(scope, AdapterErrorCodes.Disconnected, "The ViceSharp instance is disconnected.");
            if (scope.ExpectedRevision is { } expected && expected != initial.StateRevision)
                return RevisionChanged<T>(scope, initial.StateRevision);
            if (!initial.Capabilities.Items.Any(item => item.Id == capability))
                return Failure<T>(scope, AdapterErrorCodes.Unsupported, "ViceSharp did not advertise this inspection operation.");
            var (value, upstream) = await inspect(initial.StateRevision, token).ConfigureAwait(false);
            var current = Update(upstream);
            return current.StateRevision == initial.StateRevision
                ? AdapterResult<T>.Success(value) : RevisionChanged<T>(scope, current.StateRevision);
        }
        catch (Exception error) when (ViceSharpAdapterFactory.CanMap(error))
        {
            return AdapterResult<T>.Failure(ReportError(error, token) with { OperationId = scope.OperationId });
        }
        finally { _reads.Release(); }
    }

    private static ImmutableArray<IRegisterPort.RegisterValue> Values(MachineStateDto values) =>
    [
        Byte("a", values.A), Byte("x", values.X), Byte("y", values.Y), Byte("s", values.S), Byte("p", values.P),
        new("pc", 16, [(byte)(values.Pc >> 8), (byte)values.Pc], Writable: false),
    ];

    private static IRegisterPort.RegisterValue Byte(string id, uint value) => new(id, 8, [(byte)value], Writable: false);

    private static AdapterResult<T> Failure<T>(SessionOperation scope, string code, string message) where T : class =>
        AdapterResult<T>.Failure(new(code, message, scope.OperationId));

    private static AdapterResult<T> RevisionChanged<T>(SessionOperation scope, ulong revision) where T : class =>
        AdapterResult<T>.Failure(new(AdapterErrorCodes.RevisionConflict, "The ViceSharp state revision changed.", scope.OperationId, revision));
}
