using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RetroIde.Emulation;

namespace RetroIde.Adapters.Vice;

internal sealed record ViceWorker(int ProcessId, DateTime StartedUtc, string Executable, int Port, string Bundle, string Version)
{
    internal const string Endpoint = "viceManagedInstance";

    internal static string SessionDirectory(Guid id)
    {
        var root = Environment.GetEnvironmentVariable("RETROIDE_VICE_STATE_ROOT");
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RetroIde", "vice");
        return Path.Combine(root, id.ToString("N"));
    }

    internal static Process Start(SessionTarget.Launch launch, JsonElement settings, string directory, out int port)
    {
        if (!launch.Arguments.IsDefaultOrEmpty && !launch.Arguments.SequenceEqual(
            ["-binarymonitor", "-binarymonitoraddress", "ip4://127.0.0.1:{monitorPort}"], StringComparer.Ordinal))
            throw new ArgumentException("Use the VICE monitor settings to configure its loopback address.", nameof(launch));

        var configured = ReadPort(settings);
        var listener = new TcpListener(IPAddress.Loopback, configured);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var executable = Path.GetFullPath(launch.ExecutablePath);
        var executableDirectory = Path.GetDirectoryName(executable)!;
        var bundleRoot = Directory.GetParent(executableDirectory)?.FullName ?? executableDirectory;
        var dataDir = Environment.GetEnvironmentVariable("RETROIDE_VICE_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
            dataDir = Path.Combine(bundleRoot, "share", "vice");
        if (!Directory.Exists(dataDir))
            throw new DirectoryNotFoundException("The configured VICE data directory is unavailable.");

        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory };
        var config = Directory.CreateDirectory(Path.Combine(directory, "config")).FullName;
        info.Environment["XDG_CONFIG_HOME"] = config;
        info.Environment["XDG_DATA_HOME"] = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName;
        if (OperatingSystem.IsLinux() && Directory.Exists(Path.Combine(bundleRoot, "lib")))
            info.Environment["LD_LIBRARY_PATH"] = Path.Combine(bundleRoot, "lib");
        foreach (var argument in new[] { "-default", "-directory", dataDir, "+sound", "-binarymonitor",
                     "-binarymonitoraddress", $"ip4://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}" })
            info.ArgumentList.Add(argument);

        return Process.Start(info) ?? throw new InvalidOperationException("The packaged VICE process did not start.");
    }

    internal static async Task<ViceMonitor> ConnectAsync(Process process, int port, bool retry, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        while (!process.HasExited)
        {
            try { return await ViceMonitor.ConnectAsync(port, timeout.Token).ConfigureAwait(false); }
            catch (SocketException error) when (retry && error.SocketErrorCode == SocketError.ConnectionRefused)
            {
                await Task.Delay(75, timeout.Token).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("The packaged VICE process exited before its monitor was ready.");
    }

    internal static async Task StoreAsync(string directory, Process process, int port, SessionRequest request, CancellationToken token)
    {
        var descriptor = new ViceWorker(process.Id, process.StartTime.ToUniversalTime(),
            Path.GetFullPath(((SessionTarget.Launch)request.Target).ExecutablePath).Replace('\\', '/'),
            port, request.BundleId, request.BundleVersion);
        var temporary = Path.Combine(directory, "worker.pending");
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(descriptor), token).ConfigureAwait(false);
        File.Move(temporary, Path.Combine(directory, "worker.json"));
    }

    internal static async Task<(Process Process, int Port)> ReopenAsync(string directory, SessionRequest request, CancellationToken token)
    {
        var path = Path.Combine(directory, "worker.json");
        var stored = JsonSerializer.Deserialize<ViceWorker>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false))
            ?? throw new InvalidDataException("The VICE worker identity was empty.");
        if (!string.Equals(stored.Bundle, request.BundleId, StringComparison.Ordinal) ||
            !string.Equals(stored.Version, request.BundleVersion, StringComparison.Ordinal) ||
            stored.Port is < 1 or > 65535)
            throw new InvalidDataException("The VICE worker belongs to another bundle or version.");

        Process instance;
        try { instance = Process.GetProcessById(stored.ProcessId); }
        catch (ArgumentException error) { throw new FileNotFoundException("The VICE worker exited.", path, error); }
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var executable = instance.MainModule?.FileName.Replace('\\', '/');
            if (instance.HasExited || instance.StartTime.ToUniversalTime() != stored.StartedUtc ||
                !string.Equals(stored.Executable, executable, comparison))
                throw new FileNotFoundException("The original VICE worker is no longer available.", path);
            return (instance, stored.Port);
        }
        catch
        {
            instance.Dispose();
            throw;
        }
    }

    internal static async Task StopAsync(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (Win32Exception) when (process.HasExited) { }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
    }

    private static int ReadPort(JsonElement settings)
    {
        if (settings.ValueKind == JsonValueKind.Undefined)
            return 0;
        if (settings.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("VICE settings must be a JSON object.", nameof(settings));
        if (!settings.TryGetProperty("monitorPort", out var port))
            return 0;
        if (port.ValueKind != JsonValueKind.Number || !port.TryGetInt32(out var value) || value is < 0 or > 65535)
            throw new ArgumentException("The VICE monitor port must be between 0 and 65535.", nameof(settings));
        return value;
    }
}
