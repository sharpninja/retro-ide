using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using RetroIde.Emulation;

namespace RetroIde.Adapters.Vice;

/// <summary>Opens packaged x64sc workers through their version 2 binary monitor.</summary>
public sealed class ViceAdapterFactory : IEmulatorAdapterFactory
{
    private const string Id = "vice-binary-monitor";

    /// <inheritdoc />
    public ValueTask<AdapterResult<AdapterDescriptor>> DescribeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(AdapterResult<AdapterDescriptor>.Success(new(
            Id, [AdapterContract.CurrentVersion], [SessionMode.Launch, SessionMode.Attach], ["6502"])));
    }

    /// <inheritdoc />
    public async ValueTask<AdapterResult<IEmulatorSession>> OpenAsync(SessionRequest request, CancellationToken cancellationToken)
    {
        if (request.ContractVersion != AdapterContract.CurrentVersion)
            return Failure(AdapterErrorCodes.Incompatible, "The VICE binding requires the current adapter contract.");
        var launch = request.Target as SessionTarget.Launch;
        var settings = ReadSettings(request.ProviderSettings);
        var instance = launch is not null ? Guid.NewGuid() : FindInstance(request.Target, settings);
        if (instance == Guid.Empty)
            return Failure(AdapterErrorCodes.InvalidArgument, "A VICE attach target must name a managed local instance.");
        var identity = new SessionIdentity(Id, request.BundleId, request.BundleVersion, instance);
        if (request.Target is SessionTarget.Attach { ExpectedInstance: { } expected } && expected != identity)
            return Failure(AdapterErrorCodes.Incompatible, "The requested VICE instance belongs to another binding.");

        Process? process = null;
        ViceMonitor? monitor = null;
        FileStream? lease = null;
        var retained = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resumeOnLaunch = launch is not null && ReadResumeOnLaunch(settings);
            var directory = ViceWorker.SessionDirectory(instance);
            if (launch is not null)
                CreateDirectory(directory);
            lease = new FileStream(Path.Combine(directory, "attachment.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            int port;
            if (launch is null)
                (process, port) = await ViceWorker.ReopenAsync(directory, request, cancellationToken).ConfigureAwait(false);
            else
                process = ViceWorker.Start(launch, settings, directory, out port);

            monitor = await ViceWorker.ConnectAsync(process, port, retry: launch is not null, cancellationToken).ConfigureAwait(false);
            var inspection = await ViceInspection.NegotiateAsync(monitor, cancellationToken).ConfigureAwait(false);
            if (!monitor.Connected || monitor.Execution != ExecutionStatus.Paused)
                return Failure(AdapterErrorCodes.Disconnected, "The VICE monitor did not report a paused guest.");
            if (resumeOnLaunch)
                await monitor.ResumeAsync(cancellationToken).ConfigureAwait(false);
            var close = launch?.ClosePolicy ?? SessionClosePolicy.Detach;
            if (launch is not null && close == SessionClosePolicy.Detach)
                await ViceWorker.StoreAsync(directory, process, port, request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var session = new ViceSession(identity, close, process, monitor, inspection, lease, createdWorker: launch is not null);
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
                await ReleaseFailedOpenAsync(monitor, process, lease, stop: launch is not null).ConfigureAwait(false);
        }
    }

    private static async Task ReleaseFailedOpenAsync(ViceMonitor? monitor, Process? process, FileStream? lease, bool stop)
    {
        using (process)
        using (lease)
        {
            try
            {
                if (monitor is not null)
                    await monitor.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (process is not null && stop)
                    await ViceWorker.StopAsync(process).ConfigureAwait(false);
            }
        }
    }

    internal static bool CanMap(Exception error) => error is IOException or InvalidDataException or SocketException or
        ArgumentException or Win32Exception or InvalidOperationException or OperationCanceledException or JsonException or ViceMonitorException;

    internal static AdapterError Map(Exception error, CancellationToken cancellationToken) => error switch
    {
        OperationCanceledException when cancellationToken.IsCancellationRequested => new(AdapterErrorCodes.Cancelled, "The VICE request was cancelled."),
        OperationCanceledException => new(AdapterErrorCodes.Timeout, "The VICE worker did not answer before the deadline."),
        FileNotFoundException or DirectoryNotFoundException => new(AdapterErrorCodes.Unavailable, error.Message),
        SocketException or EndOfStreamException => new(AdapterErrorCodes.Disconnected, "The VICE monitor connection is unavailable."),
        IOException => new(AdapterErrorCodes.Disconnected, error.Message),
        ArgumentException => new(AdapterErrorCodes.InvalidArgument, error.Message),
        InvalidDataException or JsonException => new(AdapterErrorCodes.Incompatible, error.Message),
        ViceMonitorException { Code: 0x83 } => new(AdapterErrorCodes.Unsupported, error.Message),
        ViceMonitorException { Code: 0x81 } => new(AdapterErrorCodes.InvalidArgument, error.Message),
        _ => new(AdapterErrorCodes.Failed, error.Message)
    };

    private static Guid FindInstance(SessionTarget target, JsonElement settings)
    {
        if (target is not SessionTarget.Attach attach || !string.Equals(attach.EndpointReference, ViceWorker.Endpoint, StringComparison.Ordinal))
            return Guid.Empty;
        if (attach.ExpectedInstance is { } expected)
            return expected.InstanceId;
        return settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("instanceId", out var instance) &&
            instance.ValueKind == JsonValueKind.String && instance.TryGetGuid(out var id) ? id : Guid.Empty;
    }

    private static JsonElement ReadSettings(JsonElement? settings) =>
        settings is { ValueKind: JsonValueKind.Object } provider && provider.TryGetProperty("settings", out var item) ? item : default;

    private static bool ReadResumeOnLaunch(JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty("startRunning", out var value))
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException("VICE startRunning must be a boolean.", nameof(settings)),
        };
    }

    private static void CreateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static AdapterResult<IEmulatorSession> Failure(string code, string message) =>
        AdapterResult<IEmulatorSession>.Failure(new(code, message));
}
