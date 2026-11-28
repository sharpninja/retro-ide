using System.Text.Json;
using Grpc.Core;
using RetroIde.Adapters.ViceSharp.Protocol;
using RetroIde.Emulation;

namespace RetroIde.Adapters.ViceSharp;

/// <summary>Attaches the IDE to an existing, operator-configured ViceSharp gRPC session.</summary>
public sealed class ViceSharpAdapterFactory : IEmulatorAdapterFactory
{
    private const string Id = "vice-sharp-grpc";

    /// <inheritdoc />
    public ValueTask<AdapterResult<AdapterDescriptor>> DescribeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(AdapterResult<AdapterDescriptor>.Success(new(
            Id, [AdapterContract.CurrentVersion], [SessionMode.Attach], ["6502"])));
    }

    /// <inheritdoc />
    public async ValueTask<AdapterResult<IEmulatorSession>> OpenAsync(Emulation.SessionRequest request, CancellationToken cancellationToken)
    {
        if (request.ContractVersion != AdapterContract.CurrentVersion)
            return Failure(AdapterErrorCodes.Incompatible, "The ViceSharp binding requires the current adapter contract.");
        if (request.Target is not SessionTarget.Attach attach)
            return Failure(AdapterErrorCodes.Unsupported, "Use a configured ViceSharp gRPC endpoint to attach.");
        if (attach.ExpectedInstance is { } expected &&
            (!string.Equals(expected.AdapterId, Id, StringComparison.Ordinal) ||
             !string.Equals(expected.BundleId, request.BundleId, StringComparison.Ordinal) ||
             !string.Equals(expected.BundleVersion, request.BundleVersion, StringComparison.Ordinal) ||
             expected.InstanceId == Guid.Empty))
            return Failure(AdapterErrorCodes.Incompatible, "The saved ViceSharp identity belongs to another binding.");

        ViceSharpClient? client = null;
        var retained = false;
        try
        {
            var connection = await ViceSharpConnection.LoadAsync(attach, request.ProviderSettings, cancellationToken).ConfigureAwait(false);
            client = new(connection);
            var status = await client.ReadStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(status.ModelId, "c64", StringComparison.Ordinal))
                return Failure(AdapterErrorCodes.Unsupported, "This ViceSharp binding supports the C64 inspection layout.");

            var canInspect = status.RunState != EmulatorRunState.Faulted;
            var registers = canInspect && await IsAvailableAsync(() => client.ReadRegistersAsync(cancellationToken)).ConfigureAwait(false);
            var memory = canInspect && await IsAvailableAsync(() => client.ReadMemoryAsync(0, 1, cancellationToken)).ConfigureAwait(false);
            var identity = new SessionIdentity(Id, request.BundleId, request.BundleVersion, connection.Instance);
            var session = new ViceSharpSession(identity, client, status, registers, memory);
            retained = true;
            return AdapterResult<IEmulatorSession>.Success(session);
        }
        catch (Exception error) when (CanMap(error))
        {
            return AdapterResult<IEmulatorSession>.Failure(Map(error, cancellationToken));
        }
        finally
        {
            if (!retained)
                client?.Dispose();
        }
    }

    internal static bool CanMap(Exception error) => error is IOException or InvalidDataException or ArgumentException or
        OperationCanceledException or JsonException or ObjectDisposedException or HttpRequestException or RpcException or ViceSharpResponseException;

    internal static AdapterError Map(Exception error, CancellationToken token) => error switch
    {
        OperationCanceledException when token.IsCancellationRequested => new(AdapterErrorCodes.Cancelled, "The ViceSharp request was cancelled."),
        RpcException { StatusCode: StatusCode.Cancelled } when token.IsCancellationRequested =>
            new(AdapterErrorCodes.Cancelled, "The ViceSharp request was cancelled."),
        OperationCanceledException or RpcException { StatusCode: StatusCode.DeadlineExceeded } =>
            new(AdapterErrorCodes.Timeout, "The ViceSharp host did not reply before its deadline."),
        RpcException { StatusCode: StatusCode.PermissionDenied or StatusCode.Unauthenticated } =>
            new(AdapterErrorCodes.PermissionDenied, "The ViceSharp host rejected the connection's authority."),
        RpcException { StatusCode: StatusCode.Unimplemented } or ViceSharpResponseException { Code: RpcStatusCode.NotImplemented } =>
            new(AdapterErrorCodes.Unsupported, "The ViceSharp host does not implement this operation."),
        FileNotFoundException or DirectoryNotFoundException or ViceSharpResponseException { Code: RpcStatusCode.NotFound or RpcStatusCode.Unavailable } =>
            new(AdapterErrorCodes.Unavailable, "The configured ViceSharp resource or session is unavailable."),
        RpcException { StatusCode: StatusCode.Unavailable } or HttpRequestException or ObjectDisposedException =>
            new(AdapterErrorCodes.Disconnected, "The ViceSharp gRPC connection was lost."),
        ArgumentException or ViceSharpResponseException { Code: RpcStatusCode.InvalidArgument } =>
            new(AdapterErrorCodes.InvalidArgument, "The ViceSharp request or settings are invalid."),
        InvalidDataException or JsonException =>
            new(AdapterErrorCodes.Incompatible, "The ViceSharp host or connection settings do not match the expected protocol."),
        ViceSharpResponseException { Code: RpcStatusCode.FailedPrecondition } =>
            new(AdapterErrorCodes.InvalidState, "The current ViceSharp instance state does not allow this operation."),
        _ => new(AdapterErrorCodes.Failed, "The ViceSharp operation could not be completed.")
    };

    private static async Task<bool> IsAvailableAsync(Func<Task> probe)
    {
        try
        {
            await probe().ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is RpcException { StatusCode: StatusCode.Unimplemented } or
            ViceSharpResponseException { Code: RpcStatusCode.NotImplemented })
        {
            return false;
        }
    }

    private static AdapterResult<IEmulatorSession> Failure(string code, string message) =>
        AdapterResult<IEmulatorSession>.Failure(new(code, message));
}
