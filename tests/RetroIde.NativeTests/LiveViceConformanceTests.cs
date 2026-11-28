using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;

namespace RetroIde.NativeTests;

internal static class LiveViceConformanceTests
{
    /// <summary>TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-017#ac-test-machine-descriptor-contract.</summary>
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
            var (workspace, project, pin) = await InstallAsync(fixture, scratch, token).ConfigureAwait(false);
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "vice.json"), token).ConfigureAwait(false));
            var provider = settings.RootElement.GetProperty("connection").Clone();
            var launch = new EmulatorSessionPlan("vice", new EmulatorConnection.Launch("emulator", [], SessionClosePolicy.Detach), provider);
            await using var original = Required(await workspace.OpenCapturedAsync(project, pin, launch, token).ConfigureAwait(false));
            var identity = original.InitialState.Identity;
            using var native = await ObserveWorkerAsync(stateRoot, identity.InstanceId, token).ConfigureAwait(false);
            try
            {
                await VerifyInspectionAsync(original, token).ConfigureAwait(false);
                await original.CloseAndReleaseAsync(Guid.NewGuid(), "vice-probe", token).ConfigureAwait(false);
                if (native.HasExited)
                    throw new InvalidOperationException("Detaching terminated the independently owned VICE worker.");

                var attach = new EmulatorSessionPlan("vice", new EmulatorConnection.Attach("viceManagedInstance", identity), provider);
                await using var reopened = Required(await workspace.OpenCapturedAsync(project, pin, attach, token).ConfigureAwait(false));
                if (reopened.InitialState.Identity != identity || reopened.InitialState.StateRevision <= original.InitialState.StateRevision)
                    throw new InvalidOperationException("VICE did not return the original instance with a newer connection state.");
                await VerifyInspectionAsync(reopened, token).ConfigureAwait(false);
                await VerifyIsolationAsync(workspace, project, pin, provider, reopened, native, token).ConfigureAwait(false);
            }
            finally
            {
                if (!native.HasExited)
                    native.Kill(entireProcessTree: true);
                await native.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            Console.WriteLine($"VICE instance {identity.InstanceId:D} passed reattach, bounded raw reads, registers, stale revision and worker isolation.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task<(EmulatorWorkspace Workspace, WorkspaceExplorer.Root Project, EmulatorBundleStore.Pin Pin)> InstallAsync(
        string fixture, DirectoryInfo scratch, CancellationToken token)
    {
        var emulatorRoot = scratch.CreateSubdirectory("emulators");
        var project = new WorkspaceExplorer.Root(Guid.NewGuid(), WorkspaceExplorer.RootKind.Project, scratch.CreateSubdirectory("project").FullName);
        var pin = new EmulatorBundleStore.Pin("official", "vice", "3.10.0",
            (await File.ReadAllTextAsync(Path.Combine(fixture, "commit.txt"), token).ConfigureAwait(false)).Trim());
        var bundle = new EmulatorBundleStore(emulatorRoot.FullName);
        var manifest = await File.ReadAllBytesAsync(Path.Combine(fixture, "manifest.json"), token).ConfigureAwait(false);
        using var zip = File.OpenRead(Path.Combine(fixture, "bundle.zip"));
        await bundle.InstallAsync(pin, RuntimeInformation.RuntimeIdentifier, AdapterContract.CurrentVersion, manifest, zip, token).ConfigureAwait(false);
        var select = new EmulatorProjectSelectionStore(project.Path, emulatorRoot.FullName, bundle);
        await select.SelectAsync(pin, RuntimeInformation.RuntimeIdentifier, AdapterContract.CurrentVersion, token).ConfigureAwait(false);
        return (new EmulatorWorkspace(emulatorRoot.FullName, NullLogger.Instance), project, pin);
    }

    private static async Task<Process> ObserveWorkerAsync(DirectoryInfo root, Guid id, CancellationToken token)
    {
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root.FullName, id.ToString("N"), "worker.json"), token)
            .ConfigureAwait(false));
        var native = Process.GetProcessById(record.RootElement.GetProperty("ProcessId").GetInt32());
        if (native.StartTime.ToUniversalTime() == record.RootElement.GetProperty("StartedUtc").GetDateTime())
            return native;
        native.Dispose();
        throw new InvalidOperationException("The VICE worker changed after launch.");
    }

    private static async Task VerifyInspectionAsync(PinnedEmulatorSession session, CancellationToken token)
    {
        var state = session.InitialState;
        if (state.Execution != ExecutionStatus.Paused || state.Capabilities.Items.Any(item => item.Id == IMachineDescriptorPort.Capability))
            throw new InvalidOperationException("The VICE binding did not report the expected raw inspection mode.");
        var scope = new SessionOperation(state.Identity, Guid.NewGuid(), "vice-probe", state.StateRevision);
        var read = new MemoryReadRequest(scope, new MemoryAddress("main", 0xfffc), 4);
        var memory = Required(await session.Control.ReadMemoryAsync(read, token).ConfigureAwait(false));
        if (memory.Data.Length != 4 || memory.Scope != scope || memory.Address != read.Address)
            throw new InvalidOperationException("The VICE memory response lost its request identity.");
        var stale = await session.Control.ReadMemoryAsync(read with { Scope = scope with { ExpectedRevision = state.StateRevision - 1 } }, token)
            .ConfigureAwait(false);
        if (stale.Succeeded || !string.Equals(stale.Error.Code, AdapterErrorCodes.RevisionConflict, StringComparison.Ordinal))
            throw new InvalidOperationException("A stale VICE memory request did not reach the revision guard.");
        if (!session.Connection.TryGetPort<IRegisterPort>(IRegisterPort.Capability, out var registers))
            throw new InvalidOperationException("The VICE binding did not advertise its verified register port.");
        var pc = Required(await registers.ReadAsync(new(scope, new("cpu", ["pc"])), token).ConfigureAwait(false));
        if (pc.Values is not [{ WidthBits: 16, Value.Length: 2, Writable: false }])
            throw new InvalidOperationException("VICE did not return the normalized 6510 program counter.");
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
        await VerifyInspectionAsync(sibling, token).ConfigureAwait(false);
        var closed = Required(await sibling.Connection.CloseAsync(new(sibling.InitialState.Identity, Guid.NewGuid(), "vice-probe"), token)
            .ConfigureAwait(false));
        if (closed.AppliedPolicy != SessionClosePolicy.StopOwnedHost)
            throw new InvalidOperationException("VICE did not apply the requested owned-child shutdown.");
    }

    private static T Required<T>(AdapterResult<T> result) where T : class =>
        result.Succeeded ? result.Value : throw new InvalidOperationException($"{result.Error.Code}: {result.Error.Message}");
}
