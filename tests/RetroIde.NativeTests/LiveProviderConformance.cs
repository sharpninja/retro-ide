using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;

namespace RetroIde.NativeTests;

internal static class LiveProviderConformance
{
    internal static async Task<(EmulatorWorkspace Workspace, WorkspaceExplorer.Root Project, EmulatorBundleStore.Pin Pin)> InstallAsync(
        string fixture, DirectoryInfo scratch, string bundleId, string version, CancellationToken token, bool selectForProject = true,
        ILogger? logger = null)
    {
        var emulatorRoot = scratch.CreateSubdirectory("emulators");
        var project = new WorkspaceExplorer.Root(Guid.NewGuid(), WorkspaceExplorer.RootKind.Project, scratch.CreateSubdirectory("project").FullName);
        var pin = new EmulatorBundleStore.Pin("official", bundleId, version,
            (await File.ReadAllTextAsync(Path.Combine(fixture, "commit.txt"), token).ConfigureAwait(false)).Trim());
        var bundle = new EmulatorBundleStore(emulatorRoot.FullName);
        var manifest = await File.ReadAllBytesAsync(Path.Combine(fixture, "manifest.json"), token).ConfigureAwait(false);
        using var zip = File.OpenRead(Path.Combine(fixture, "bundle.zip"));
        await bundle.InstallAsync(pin, RuntimeInformation.RuntimeIdentifier, AdapterContract.CurrentVersion, manifest, zip, token).ConfigureAwait(false);
        if (selectForProject)
        {
            var select = new EmulatorProjectSelectionStore(project.Path, emulatorRoot.FullName, bundle);
            await select.SelectAsync(pin, RuntimeInformation.RuntimeIdentifier, AdapterContract.CurrentVersion, token).ConfigureAwait(false);
        }
        return (new EmulatorWorkspace(emulatorRoot.FullName, logger ?? NullLogger.Instance), project, pin);
    }

    internal static async Task InspectRawAsync(PinnedEmulatorSession session, ExecutionStatus expected, CancellationToken token)
    {
        var state = session.InitialState;
        if (state.Execution != expected || state.Capabilities.Items.Any(item => item.Id == IMachineDescriptorPort.Capability))
            throw new InvalidOperationException("The installed binding did not report the expected raw inspection mode.");
        var scope = new SessionOperation(state.Identity, Guid.NewGuid(), "provider-probe", state.StateRevision);
        var descriptor = await session.Control.DescribeMachineAsync(scope, token).ConfigureAwait(false);
        if (descriptor.Succeeded || !string.Equals(descriptor.Error.Code, AdapterErrorCodes.Unsupported, StringComparison.Ordinal))
            throw new InvalidOperationException("The raw provider did not distinguish unsupported machine descriptions.");
        var read = new MemoryReadRequest(scope, new MemoryAddress("main", 0xfffc), 4);
        var memory = Required(await session.Control.ReadMemoryAsync(read, token).ConfigureAwait(false));
        if (memory.Data.Length != 4 || memory.Scope != scope || memory.Address != read.Address)
            throw new InvalidOperationException("The memory response lost its request identity.");
        var stale = await session.Control.ReadMemoryAsync(read with { Scope = scope with { ExpectedRevision = state.StateRevision - 1 } }, token)
            .ConfigureAwait(false);
        if (stale.Succeeded || !string.Equals(stale.Error.Code, AdapterErrorCodes.RevisionConflict, StringComparison.Ordinal))
            throw new InvalidOperationException("A stale memory request did not reach the revision guard.");
        if (!session.Connection.TryGetPort<IRegisterPort>(IRegisterPort.Capability, out var registers))
            throw new InvalidOperationException("The binding did not advertise its verified register port.");
        var pc = Required(await registers.ReadAsync(new(scope, new("cpu", ["pc"])), token).ConfigureAwait(false));
        if (pc.Values is not [{ WidthBits: 16, Value.Length: 2, Writable: false }])
            throw new InvalidOperationException("The binding did not return the normalized 6510 program counter.");
        var other = scope with { Session = state.Identity with { InstanceId = Guid.NewGuid() } };
        var crossed = await registers.ReadAsync(new(other, new("cpu", ["pc"])), token).ConfigureAwait(false);
        if (crossed.Succeeded || !string.Equals(crossed.Error.Code, AdapterErrorCodes.Incompatible, StringComparison.Ordinal))
            throw new InvalidOperationException("Register inspection accepted a different session identity.");
    }

    internal static T Required<T>(AdapterResult<T> result) where T : class =>
        result.Succeeded ? result.Value : throw new InvalidOperationException($"{result.Error.Code}: {result.Error.Message}");
}
