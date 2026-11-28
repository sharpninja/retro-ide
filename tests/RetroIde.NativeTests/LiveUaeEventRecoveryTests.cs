using System.Diagnostics;
using System.Text.Json;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using static RetroIde.NativeTests.LiveProviderConformance;

namespace RetroIde.NativeTests;

internal static class LiveUaeEventRecoveryTests
{
    /// <summary>TEST-RETRO-002#verify-ac-capability-negotiation. Exercise recovery and distinct faults through the installed UAE HTTP binding.</summary>
    internal static async Task RunAsync()
    {
        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
            ?? throw new InvalidOperationException("The pinned UAE event fixture root is required.");
        var scratch = Directory.CreateTempSubdirectory("retro-ide-live-uae-events-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        try
        {
            var (workspace, project, pin) = await InstallAsync(fixture, scratch, "uae", "1.0.0", token).ConfigureAwait(false);
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "uae.json"), token).ConfigureAwait(false));
            var preset = ProjectLaunchPreset.Parse(settings.RootElement) ?? throw new InvalidOperationException("Invalid UAE preset.");
            var primary = Required(await workspace.OpenCapturedAsync(project, pin, preset.Plan, token).ConfigureAwait(false));
            await using var primaryLifetime = primary.ConfigureAwait(false);
            var sibling = Required(await workspace.OpenCapturedAsync(project, pin, preset.Plan, token).ConfigureAwait(false));
            await using var siblingLifetime = sibling.ConfigureAwait(false);
            var first = primary.InitialState;
            var second = sibling.InitialState;
            var control = primary.Control.WatchAsync(first.Cursor, token).GetAsyncEnumerator(token);
            await using var readerLifetime = control.ConfigureAwait(false);
            await UntilAsync(control, item => item.Value is SessionEventStreamStatus { Available: true }, token).ConfigureAwait(false);
            await ChangeRouteAsync(fixture, first.Identity.InstanceId, "events", token).ConfigureAwait(false);
            var degraded = await UntilAsync(control, item => item.Value is SessionEventStreamStatus { Available: false }, token).ConfigureAwait(false);
            if (degraded.Value?.Cursor != first.Cursor || primary.Control.State.Lifecycle != SessionLifecycle.Connected)
                throw new InvalidOperationException("The event-only outage changed the observed connection or cursor.");
            await ChangeRouteAsync(fixture, first.Identity.InstanceId, "open", token).ConfigureAwait(false);
            await UntilAsync(control, item => item.Value is SessionEventStreamStatus { Available: true }, token).ConfigureAwait(false);
            await ChangeRouteAsync(fixture, first.Identity.InstanceId, "events", token).ConfigureAwait(false);
            await UntilAsync(control, item => item.Value is SessionEventStreamStatus { Available: false }, token).ConfigureAwait(false);
            await VerifyIsolatedWorkerFaultAsync(fixture, first, control, token).ConfigureAwait(false);

            var running = Required(await sibling.Control.ReadAsync(token).ConfigureAwait(false));
            if (running.Identity != second.Identity || running.Execution != ExecutionStatus.Running)
                throw new InvalidOperationException("The worker fault disturbed its sibling.");
            var other = sibling.Control.WatchAsync(second.Cursor, token).GetAsyncEnumerator(token);
            await using var otherLifetime = other.ConfigureAwait(false);
            await UntilAsync(other, item => item.Value is SessionEventStreamStatus { Available: true }, token).ConfigureAwait(false);
            await ChangeRouteAsync(fixture, second.Identity.InstanceId, "host", token).ConfigureAwait(false);
            await UntilAsync(other, item => !item.Succeeded && string.Equals(item.Error.Code, AdapterErrorCodes.Disconnected, StringComparison.Ordinal),
                token).ConfigureAwait(false);
            if (sibling.Control.State.Lifecycle != SessionLifecycle.Disconnected || sibling.Control.State.Cursor != second.Cursor ||
                primary.Control.State.Lifecycle != SessionLifecycle.Faulted)
                throw new InvalidOperationException("Control transport loss did not preserve distinct per-instance dispositions.");
            await ChangeRouteAsync(fixture, second.Identity.InstanceId, "open", token).ConfigureAwait(false);
            await other.DisposeAsync().ConfigureAwait(false);
            if (!await sibling.AbortLaunchAndReleaseAsync(Guid.NewGuid(), "uae-event-probe", token).ConfigureAwait(false))
                throw new InvalidOperationException("The verification host could not stop the independently owned sibling afterward.");

            Console.WriteLine($"UAE event feed recovered, native worker {first.Identity.InstanceId:D} faulted, and sibling {second.Identity.InstanceId:D} reported isolated host loss.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task VerifyIsolatedWorkerFaultAsync(string fixture, SessionState first,
        IAsyncEnumerator<AdapterResult<SessionEvent>> control, CancellationToken token)
    {
        await StopFixtureWorkerAsync(fixture, first.Identity.InstanceId, token).ConfigureAwait(false);
        var fault = await UntilAsync(control, item => item.Value is SessionStateChanged { State.Lifecycle: SessionLifecycle.Faulted }, token)
            .ConfigureAwait(false);
        if (fault.Value!.Cursor.Session != first.Identity || fault.Value.StateRevision <= first.StateRevision)
            throw new InvalidOperationException("The worker fault lost its authoritative identity or revision.");
    }

    internal static async Task StopFixtureWorkerAsync(string fixture, Guid instance, CancellationToken token)
    {
        var path = Path.Combine(fixture, "host-state", "instances", $"instance-{instance:N}", "UAE40-v1.fs-uae");
        foreach (var candidate in Process.GetProcessesByName("fs-uae"))
        {
            using (candidate)
            {
                string args;
                try { args = await File.ReadAllTextAsync($"/proc/{candidate.Id}/cmdline", token).ConfigureAwait(false); }
                catch (IOException) { continue; }
                if (!args.Split('\0').Contains(path, StringComparer.Ordinal))
                    continue;
                candidate.Kill();
                await candidate.WaitForExitAsync(token).ConfigureAwait(false);
                return;
            }
        }
        throw new InvalidOperationException("Could not identify the fixture's native UAE worker.");
    }

    private static async Task<AdapterResult<SessionEvent>> UntilAsync(IAsyncEnumerator<AdapterResult<SessionEvent>> reader,
        Func<AdapterResult<SessionEvent>, bool> expected, CancellationToken token)
    {
        while (await reader.MoveNextAsync().AsTask().WaitAsync(token).ConfigureAwait(false))
        {
            var item = reader.Current;
            if (expected(item))
                return item;
            if (!item.Succeeded)
                throw new InvalidOperationException($"Unexpected UAE event result {item.Error.Code}.");
        }
        throw new InvalidOperationException("The UAE event stream ended before the expected observation.");
    }

    internal static async Task ChangeRouteAsync(string fixture, Guid instance, string mode, CancellationToken token)
    {
        var path = Path.Combine(fixture, "event-fault.txt");
        var pending = path + ".tmp";
        await File.WriteAllTextAsync(pending, $"{mode} instance-{instance:N}", token).ConfigureAwait(false);
        File.Move(pending, path, overwrite: true);
    }
}
