using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using RetroIde.Emulation;

namespace RetroIde.Adapters.Vice;

internal sealed class ViceMonitor : IAsyncDisposable
{
    private const int ResponseHeaderSize = 12;
    private const int RequestHeaderSize = 11;
    private const int MaximumBody = 1024 * 1024;
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _exchange = new(1, 1);
    private readonly Task _reader;
    private Pending? _pending;
    private uint _nextRequest;
    private int _closed;
    private int _execution = (int)ExecutionStatus.Unknown;

    internal ViceMonitor(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        _reader = ReceiveAsync();
    }

    internal bool Connected => Volatile.Read(ref _closed) == 0;
    internal ExecutionStatus Execution => (ExecutionStatus)Volatile.Read(ref _execution);
    internal event EventHandler? Changed;

    internal async Task ResumeAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Changed += OnExecutionChanged;
        try
        {
            _ = await ExchangeAsync(0xaa, ReadOnlyMemory<byte>.Empty, timeout.Token).ConfigureAwait(false);
            OnExecutionChanged(this, EventArgs.Empty);
            await changed.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (!Connected || Execution != ExecutionStatus.Running)
                throw new IOException("The VICE monitor did not confirm that the guest resumed.");
        }
        finally { Changed -= OnExecutionChanged; }

        void OnExecutionChanged(object? sender, EventArgs args)
        {
            if (!Connected || Execution == ExecutionStatus.Running)
                changed.TrySetResult();
        }
    }

    internal static async Task<ViceMonitor> ConnectAsync(int port, CancellationToken cancellationToken)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
            return new ViceMonitor(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal async Task<byte[]> ExchangeAsync(byte command, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        if (body.Length > MaximumBody)
            throw new ArgumentOutOfRangeException(nameof(body));

        await _exchange.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Connected)
                throw new IOException("The VICE monitor connection is closed.");

            var requestId = unchecked(++_nextRequest);
            if (requestId == uint.MaxValue)
                requestId = unchecked(++_nextRequest);
            var pending = new Pending(requestId, command);
            var packet = new byte[RequestHeaderSize + body.Length];
            packet[0] = 2;
            packet[1] = 2;
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2), body.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(6), requestId);
            packet[10] = command;
            body.CopyTo(packet.AsMemory(RequestHeaderSize));

            Volatile.Write(ref _pending, pending);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await _stream.WriteAsync(packet, timeout.Token).ConfigureAwait(false);
                var response = await pending.Completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (response.Error != 0)
                    throw new ViceMonitorException(response.Error);
                return response.Body;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
            {
                Disconnect();
                throw;
            }
            finally { Volatile.Write(ref _pending, null); }
        }
        finally { _exchange.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        Disconnect();
        await _reader.ConfigureAwait(false);
    }

    private async Task ReceiveAsync()
    {
        var header = new byte[ResponseHeaderSize];
        try
        {
            while (Connected)
            {
                await _stream.ReadExactlyAsync(header).ConfigureAwait(false);
                var size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2));
                if (header[0] != 2 || header[1] != 2 || size is < 0 or > MaximumBody)
                    throw new InvalidDataException("VICE returned an invalid binary monitor header.");

                var body = new byte[size];
                await _stream.ReadExactlyAsync(body).ConfigureAwait(false);
                Dispatch(header, body);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
        {
            Disconnect(error);
        }
    }

    private void Dispatch(byte[] header, byte[] body)
    {
        var id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        var response = header[6];
        var error = header[7];
        if (id != uint.MaxValue)
        {
            var pending = Volatile.Read(ref _pending);
            if (pending is null || pending.Id != id || (pending.Command != response && error == 0))
                throw new InvalidDataException("VICE returned an unexpected monitor response.");
            pending.Completion.TrySetResult(new Response(error, body));
            return;
        }

        if (error != 0 || (response != 0x62 && response != 0x63))
            return;
        var state = response == 0x62 ? ExecutionStatus.Paused : ExecutionStatus.Running;
        if (Interlocked.Exchange(ref _execution, (int)state) != (int)state)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Disconnect(Exception? error = null)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        _client.Dispose();
        Volatile.Read(ref _pending)?.Completion.TrySetException(new IOException("The VICE monitor connection closed.", error));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed record Pending(uint Id, byte Command)
    {
        internal TaskCompletionSource<Response> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Response(byte Error, byte[] Body);
}

