using System.Collections.Immutable;
using RetroIde.Emulation;

namespace RetroIde.Adapters.Vice;

internal sealed partial class ViceSession
{
    private const int MaximumMemoryRead = 4096;

    public async ValueTask<AdapterResult<MemoryBlock>> ReadAsync(MemoryReadRequest request, CancellationToken cancellationToken)
    {
        var address = request.Address;
        if (address.MapRevision is not null)
            return Failure<MemoryBlock>(request.Scope, AdapterErrorCodes.Unsupported, "VICE exposes raw CPU memory in this binding.");
        if (!string.Equals(address.SpaceId, "main", StringComparison.Ordinal) || address.CpuId is not null ||
            address.MappingId is not null || request.ByteCount is < 1 or > MaximumMemoryRead ||
            address.Offset > (ulong)(65536 - request.ByteCount))
            return Failure<MemoryBlock>(request.Scope, AdapterErrorCodes.InvalidArgument, "The VICE memory range is invalid.");
        if (_inspection.CpuBank is null)
            return Failure<MemoryBlock>(request.Scope, AdapterErrorCodes.Unsupported, "The CPU bank was not advertised by VICE.");

        var failure = CheckInspection(request.Scope, out var revision);
        if (failure is not null)
            return AdapterResult<MemoryBlock>.Failure(failure);
        try
        {
            var data = await _inspection.ReadMemoryAsync(_monitor, (ushort)address.Offset, request.ByteCount, cancellationToken)
                .ConfigureAwait(false);
            return CheckInspection(request.Scope with { ExpectedRevision = revision }, out _) is { } changed
                ? AdapterResult<MemoryBlock>.Failure(changed)
                : AdapterResult<MemoryBlock>.Success(new(request.Scope, address, revision, data));
        }
        catch (Exception error) when (ViceAdapterFactory.CanMap(error))
        {
            return AdapterResult<MemoryBlock>.Failure(ViceAdapterFactory.Map(error, cancellationToken) with { OperationId = request.Scope.OperationId });
        }
    }

    public async ValueTask<AdapterResult<IRegisterPort.Snapshot>> ReadAsync(ScopedQuery<IRegisterPort.Selection> request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Payload.CpuId, "cpu", StringComparison.Ordinal))
            return Failure<IRegisterPort.Snapshot>(request.Scope, AdapterErrorCodes.InvalidArgument, "Use the main VICE CPU.");
        if (_inspection.Registers.Count == 0)
            return Failure<IRegisterPort.Snapshot>(request.Scope, AdapterErrorCodes.Unsupported, "VICE did not advertise readable registers.");
        var wanted = request.Payload.RegisterIds;
        var failure = CheckInspection(request.Scope, out var revision);
        if (failure is not null)
            return AdapterResult<IRegisterPort.Snapshot>.Failure(failure);
        try
        {
            var values = await _inspection.ReadRegistersAsync(_monitor, cancellationToken).ConfigureAwait(false);
            if (!wanted.IsDefaultOrEmpty)
            {
                var available = values.ToDictionary(item => item.Id, StringComparer.Ordinal);
                if (wanted.Any(id => !available.ContainsKey(id)) || wanted.Distinct(StringComparer.Ordinal).Count() != wanted.Length)
                    return Failure<IRegisterPort.Snapshot>(request.Scope, AdapterErrorCodes.InvalidArgument, "Select distinct registers advertised by VICE.");
                values = wanted.Select(id => available[id]).ToImmutableArray();
            }
            return CheckInspection(request.Scope with { ExpectedRevision = revision }, out _) is { } changed
                ? AdapterResult<IRegisterPort.Snapshot>.Failure(changed)
                : AdapterResult<IRegisterPort.Snapshot>.Success(new("cpu", revision, values));
        }
        catch (Exception error) when (ViceAdapterFactory.CanMap(error))
        {
            return AdapterResult<IRegisterPort.Snapshot>.Failure(ViceAdapterFactory.Map(error, cancellationToken) with { OperationId = request.Scope.OperationId });
        }
    }

    public ValueTask<AdapterResult<MutationReceipt>> WriteAsync(MutationRequest<IRegisterPort.Update> request,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(Failure<MutationReceipt>(request.Scope, AdapterErrorCodes.Unsupported, "This VICE binding advertises register reads."));

    private AdapterError? CheckInspection(SessionOperation scope, out ulong revision)
    {
        lock (_gate)
        {
            revision = _state.StateRevision;
            if (scope.Session != Identity)
                return new(AdapterErrorCodes.Incompatible, "The request belongs to another VICE instance.", scope.OperationId);
            if (scope.OperationId == Guid.Empty || string.IsNullOrWhiteSpace(scope.ActorId))
                return new(AdapterErrorCodes.PermissionDenied, "The VICE request has no actor or operation identity.", scope.OperationId);
            if (_state.Lifecycle != SessionLifecycle.Connected)
                return new(AdapterErrorCodes.Disconnected, "The VICE monitor is disconnected.", scope.OperationId);
            if (scope.ExpectedRevision is { } expected && expected != revision)
                return new(AdapterErrorCodes.RevisionConflict, "The VICE state revision changed.", scope.OperationId, revision);
            return _state.Execution == ExecutionStatus.Paused ? null
                : new(AdapterErrorCodes.InvalidState, "Pause VICE before reading the debug state.", scope.OperationId, revision);
        }
    }

    private static AdapterResult<T> Failure<T>(SessionOperation scope, string code, string message) where T : class =>
        AdapterResult<T>.Failure(new(code, message, scope.OperationId));
}
