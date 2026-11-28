using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using static RetroIde.NativeTests.LiveProviderConformance;

namespace RetroIde.NativeTests;

internal static class LiveViceConformanceTests
{
    /// <summary>TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-002#verify-ac-capability-negotiation; TEST-RETRO-017#ac-test-machine-descriptor-contract.</summary>
    internal static async Task RunAsync()
    {
        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_VICE_TEST_ROOT")
            ?? throw new InvalidOperationException("The pinned VICE bundle fixture root is required.");
        var scratch = Directory.CreateTempSubdirectory("retro-ide-live-vice-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var token = timeout.Token;
        var stateRoot = scratch.CreateSubdirectory("worker-state");
        Environment.SetEnvironmentVariable("RETROIDE_VICE_STATE_ROOT", stateRoot.FullName);
        try
        {
            var (workspace, project, pin) = await InstallAsync(fixture, scratch, "vice", "3.10.0", token).ConfigureAwait(false);
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "vice.json"), token).ConfigureAwait(false));
            var paused = JsonObject.Create(settings.RootElement.GetProperty("connection"))!;
            paused["settings"]!["startRunning"] = false;
            var provider = JsonSerializer.SerializeToElement(paused);
            var launch = new EmulatorSessionPlan("vice", new EmulatorConnection.Launch("emulator", [], SessionClosePolicy.Detach), provider);
            await using var original = Required(await workspace.OpenCapturedAsync(project, pin, launch, token).ConfigureAwait(false));
            var identity = original.InitialState.Identity;
            using var native = await ObserveWorkerAsync(stateRoot, identity.InstanceId, token).ConfigureAwait(false);
            try
            {
                await InspectRawAsync(original, ExecutionStatus.Paused, token).ConfigureAwait(false);
                await original.CloseAndReleaseAsync(Guid.NewGuid(), "vice-probe", token).ConfigureAwait(false);
                if (native.HasExited)
                    throw new InvalidOperationException("Detaching terminated the independently owned VICE worker.");

                var attach = new EmulatorSessionPlan("vice", new EmulatorConnection.Attach("viceManagedInstance", identity), provider);
                await using var reopened = Required(await workspace.OpenCapturedAsync(project, pin, attach, token).ConfigureAwait(false));
                if (reopened.InitialState.Identity != identity || reopened.InitialState.StateRevision <= original.InitialState.StateRevision)
                    throw new InvalidOperationException("VICE did not return the original instance with a newer connection state.");
                var attached = (IProvisionalEmulatorLaunch)reopened.Connection;
                var denied = await attached.AbortLaunchAsync(new(identity, Guid.NewGuid(), "vice-probe"), token).ConfigureAwait(false);
                if (denied.Succeeded || denied.Error.Code != AdapterErrorCodes.Incompatible || native.HasExited)
                    throw new InvalidOperationException("A reattached VICE connection was able to terminate a pre-existing worker.");
                await InspectRawAsync(reopened, ExecutionStatus.Paused, token).ConfigureAwait(false);
                await VerifyIsolationAsync(workspace, project, pin, provider, reopened, native, token).ConfigureAwait(false);
            }
            finally
            {
                if (!native.HasExited)
                    native.Kill(entireProcessTree: true);
                await native.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await VerifyUnadoptedExitAsync(workspace, project, pin, provider, stateRoot, token).ConfigureAwait(false);
            Console.WriteLine($"VICE instance {identity.InstanceId:D} passed reattach, bounded raw reads, registers, stale revision and worker isolation.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task VerifyUnadoptedExitAsync(EmulatorWorkspace workspace, WorkspaceExplorer.Root project, EmulatorBundleStore.Pin pin,
        JsonElement provider, DirectoryInfo stateRoot, CancellationToken token)
    {
        var launch = new EmulatorSessionPlan("vice", new EmulatorConnection.Launch("emulator", [], SessionClosePolicy.Detach), provider);
        await using var session = Required(await workspace.OpenCapturedAsync(project, pin, launch, token).ConfigureAwait(false));
        var identity = session.InitialState.Identity;
        using var native = await ObserveWorkerAsync(stateRoot, identity.InstanceId, token).ConfigureAwait(false);
        try
        {
            if (!await session.AbortLaunchAndReleaseAsync(Guid.NewGuid(), "vice-probe", token).ConfigureAwait(false) || !native.HasExited)
                throw new InvalidOperationException("The rejected VICE launch did not confirm that its native process exited.");
            Console.WriteLine($"VICE worker {identity.InstanceId:D} exited after aborting an unadopted launch.");
        }
        finally
        {
            if (!native.HasExited)
                native.Kill(entireProcessTree: true);
            await native.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static async Task<Process> ObserveWorkerAsync(DirectoryInfo root, Guid id, CancellationToken token) =>
        await FindWorkerAsync(root, id, token).ConfigureAwait(false) ??
        throw new InvalidOperationException("The VICE worker has exited.");

    internal static async Task<Process?> FindWorkerAsync(DirectoryInfo root, Guid id, CancellationToken token)
    {
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root.FullName, id.ToString("N"), "worker.json"), token)
            .ConfigureAwait(false));
        var pid = record.RootElement.GetProperty("ProcessId").GetInt32();
        Process native;
        try { native = Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
        if (native.StartTime.ToUniversalTime() == record.RootElement.GetProperty("StartedUtc").GetDateTime())
            return native;
        native.Dispose();
        throw new InvalidOperationException("The VICE worker changed after launch.");
    }

    private static async Task VerifyIsolationAsync(EmulatorWorkspace workspace, WorkspaceExplorer.Root project, EmulatorBundleStore.Pin pin,
        JsonElement provider, PinnedEmulatorSession observed, Process native, CancellationToken token)
    {
        var launch = new EmulatorSessionPlan("vice", new EmulatorConnection.Launch("emulator", [], SessionClosePolicy.StopOwnedHost), provider);
        await using var sibling = Required(await workspace.OpenCapturedAsync(project, pin, launch, token).ConfigureAwait(false));
        await using var events = observed.Connection.ReadEventsAsync(observed.InitialState.Cursor, token).GetAsyncEnumerator(token);
        var next = events.MoveNextAsync().AsTask();
        native.Kill(entireProcessTree: true);
        if (!await next.ConfigureAwait(false) || events.Current is not SessionStateChanged { State.Lifecycle: SessionLifecycle.Disconnected })
            throw new InvalidOperationException("The VICE binding missed its native monitor disconnect.");
        await InspectRawAsync(sibling, ExecutionStatus.Paused, token).ConfigureAwait(false);
        var closed = Required(await sibling.Connection.CloseAsync(new(sibling.InitialState.Identity, Guid.NewGuid(), "vice-probe"), token)
            .ConfigureAwait(false));
        if (closed.AppliedPolicy != SessionClosePolicy.StopOwnedHost)
            throw new InvalidOperationException("VICE did not apply the requested owned-child shutdown.");
    }
}
