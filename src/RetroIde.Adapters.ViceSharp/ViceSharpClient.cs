using Grpc.Core;
using Grpc.Net.Client;
using RetroIde.Adapters.ViceSharp.Protocol;

namespace RetroIde.Adapters.ViceSharp;

internal sealed class ViceSharpClient : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly Metadata _headers = new();
    private readonly EmulatorHost.EmulatorHostClient _host;
    private readonly MonitorService.MonitorServiceClient _monitor;
    private readonly string _id;

    internal ViceSharpClient(ViceSharpConnection connection)
    {
        _id = connection.HostInstance;
        if (connection.Credential is { } token)
            _headers.Add("authorization", $"Bearer {token}");
        _channel = GrpcChannel.ForAddress(connection.Endpoint, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }
        });
        _host = new EmulatorHost.EmulatorHostClient(_channel);
        _monitor = new MonitorService.MonitorServiceClient(_channel);
    }

    internal async Task<EmulatorStatusDto> ReadStatusAsync(CancellationToken token)
    {
        using var call = _host.GetStatusAsync(new SessionRequest { SessionId = _id }, _headers, Deadline(), token);
        var response = await call.ResponseAsync.ConfigureAwait(false);
        Check(response.Status);
        return ValidateInstance(response.EmulatorStatus);
    }

    internal async Task<MonitorRegistersResponse> ReadRegistersAsync(CancellationToken token)
    {
        using var call = _monitor.ReadRegistersAsync(new SessionRequest { SessionId = _id }, _headers, Deadline(), token);
        var response = await call.ResponseAsync.ConfigureAwait(false);
        Check(response.Status);
        _ = ValidateInstance(response.EmulatorStatus);
        if (response.Registers is not { } register || register.Pc > ushort.MaxValue ||
            register.A > byte.MaxValue || register.X > byte.MaxValue || register.Y > byte.MaxValue ||
            register.S > byte.MaxValue || register.P > byte.MaxValue)
            throw new InvalidDataException("ViceSharp returned invalid 6510 registers.");
        return response;
    }

    internal async Task<MonitorMemoryResponse> ReadMemoryAsync(uint address, uint count, CancellationToken token)
    {
        using var call = _monitor.ReadMemoryAsync(new MonitorReadMemoryRequest { SessionId = _id, Address = address, Length = count },
            _headers, Deadline(), token);
        var response = await call.ResponseAsync.ConfigureAwait(false);
        Check(response.Status);
        _ = ValidateInstance(response.EmulatorStatus);
        if (response.Address != address || response.Data.Length != count)
            throw new InvalidDataException("ViceSharp returned bytes for a different memory request.");
        return response;
    }

    public void Dispose() => _channel.Dispose();

    private EmulatorStatusDto ValidateInstance(EmulatorStatusDto? state) =>
        state is not null && string.Equals(state.SessionId, _id, StringComparison.Ordinal)
            ? state : throw new InvalidDataException("ViceSharp returned a different native session.");

    private static DateTime Deadline() => DateTime.UtcNow.AddSeconds(4);

    private static void Check(RpcStatus? status)
    {
        if (status is null)
            throw new InvalidDataException("ViceSharp returned a response without RPC status.");
        if (status.Code != RpcStatusCode.Ok)
            throw new ViceSharpResponseException(status.Code);
    }
}
