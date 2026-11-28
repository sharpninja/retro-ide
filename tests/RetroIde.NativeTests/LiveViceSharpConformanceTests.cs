using System.Text.Json;
using Microsoft.Extensions.Logging;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using static RetroIde.NativeTests.LiveProviderConformance;

namespace RetroIde.NativeTests;

internal static class LiveViceSharpConformanceTests
{
    /// <summary>TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-002#verify-ac-capability-negotiation; TEST-RETRO-017#ac-test-machine-descriptor-contract.</summary>
    internal static async Task RunAsync(bool verifyGuestFault = false)
    {
        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_VICESHARP_TEST_ROOT")
            ?? throw new InvalidOperationException("The pinned ViceSharp bundle fixture root is required.");
        var scratch = Directory.CreateTempSubdirectory("retro-ide-live-vice-sharp-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        using var log = LoggerFactory.Create(config => config.SetMinimumLevel(LogLevel.Warning).AddConsole(
            options => options.LogToStandardErrorThreshold = LogLevel.Warning));
        try
        {
            var (workspace, project, pin) = await InstallAsync(fixture, scratch, "vice-sharp", "1.0.0", token,
                logger: log.CreateLogger<EmulatorWorkspace>()).ConfigureAwait(false);
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "vice-sharp.json"), token)
                .ConfigureAwait(false));
            var provider = settings.RootElement.GetProperty("connection").Clone();
            var endpoint = provider.GetProperty("endpointSetting").GetString()!;
            var attach = new EmulatorSessionPlan("vice-sharp", new EmulatorConnection.Attach(endpoint), provider);
            await using var original = Required(await workspace.OpenCapturedAsync(project, pin, attach, token).ConfigureAwait(false));
            await InspectRawAsync(original, ExecutionStatus.Running, token).ConfigureAwait(false);
            var before = await ReadClockAsync(original, token).ConfigureAwait(false);
            var identity = original.InitialState.Identity;
            await original.CloseAndReleaseAsync(Guid.NewGuid(), "vice-sharp-probe", token).ConfigureAwait(false);

            var another = attach with { Connection = new EmulatorConnection.Attach(endpoint, identity) };
            await using var reopened = Required(await workspace.OpenCapturedAsync(project, pin, another, token).ConfigureAwait(false));
            if (reopened.InitialState.Identity != identity)
                throw new InvalidOperationException("ViceSharp did not reattach to its original native session ID.");
            var after = await ReadClockAsync(reopened, token).ConfigureAwait(false);
            if (after.Cycles < before.Cycles)
                throw new InvalidOperationException("ViceSharp reset the live clock when the IDE reattached.");
            var wrong = attach with { Connection = new EmulatorConnection.Attach(endpoint, identity with { InstanceId = Guid.NewGuid() }) };
            var rejected = await workspace.OpenCapturedAsync(project, pin, wrong, token).ConfigureAwait(false);
            if (rejected.Succeeded || !string.Equals(rejected.Error.Code, AdapterErrorCodes.Unavailable, StringComparison.Ordinal))
                throw new InvalidOperationException("ViceSharp did not distinguish an unrecognized backend instance.");
            if (verifyGuestFault)
                await VerifyGuestFaultAsync(fixture, workspace, project, pin, another, reopened, token).ConfigureAwait(false);
            else
            {
                await VerifyLossAsync(fixture, reopened, token).ConfigureAwait(false);
                Console.WriteLine($"ViceSharp instance {identity.InstanceId:D} passed gRPC reattach, bounded raw reads, registers, clock and control loss.");
            }
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task VerifyGuestFaultAsync(string fixture, EmulatorWorkspace workspace, WorkspaceExplorer.Root project,
        EmulatorBundleStore.Pin pin, EmulatorSessionPlan plan, PinnedEmulatorSession target, CancellationToken token)
    {
        using var ready = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture, "ready.json"), token).ConfigureAwait(false));
        var backendSibling = ready.RootElement.GetProperty("siblingId").GetString()
            ?? throw new InvalidOperationException("The ViceSharp fixture did not name its sibling.");
        if (!backendSibling.StartsWith("emulator-", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid ViceSharp sibling identity.");
        var siblingId = Guid.ParseExact(backendSibling.AsSpan("emulator-".Length), "N");
        var before = target.InitialState;
        var connection = (EmulatorConnection.Attach)plan.Connection;
        var siblingPlan = plan with { Connection = connection with { ExpectedInstance = before.Identity with { InstanceId = siblingId } } };
        await using var sibling = Required(await workspace.OpenCapturedAsync(project, pin, siblingPlan, token).ConfigureAwait(false));
        var initialClock = await ReadClockAsync(sibling, token).ConfigureAwait(false);
        await using var changes = target.Control.WatchAsync(before.Cursor, token).GetAsyncEnumerator(token);
        var observing = changes.MoveNextAsync().AsTask();
        await File.WriteAllTextAsync(Path.Combine(fixture, "fault.request"), "fault one C64 guest", token).ConfigureAwait(false);
        var fault = await WaitForGuestFaultAsync(changes, observing, token).ConfigureAwait(false);
        if (fault.Identity != before.Identity || fault.StateRevision <= before.StateRevision ||
            fault.Execution != ExecutionStatus.Stopped || !fault.Capabilities.Items.IsEmpty ||
            string.IsNullOrWhiteSpace(fault.FaultDiagnostic))
            throw new InvalidOperationException("The affected ViceSharp guest lost its identity, fault diagnostics, or read-only state.");
        var surviving = Required(await sibling.Control.ReadAsync(token).ConfigureAwait(false));
        var survivingClock = await ReadClockAsync(sibling, token).ConfigureAwait(false);
        if (surviving.Identity.InstanceId != siblingId || surviving.Lifecycle != SessionLifecycle.Connected ||
            surviving.Execution != ExecutionStatus.Running || survivingClock.Cycles <= initialClock.Cycles)
            throw new InvalidOperationException("The unaffected ViceSharp guest stopped advancing.");
        await using var inspected = Required(await workspace.OpenCapturedAsync(project, pin, plan, token).ConfigureAwait(false));
        if (inspected.InitialState.Identity != fault.Identity || inspected.InitialState.Lifecycle != SessionLifecycle.Faulted ||
            !inspected.InitialState.Capabilities.Items.IsEmpty)
            throw new InvalidOperationException("The faulted ViceSharp guest could not be inspected independently.");
        Console.WriteLine($"ViceSharp isolated fault {fault.Identity.InstanceId:D}; sibling {siblingId:D} advanced from {initialClock.Cycles} to {survivingClock.Cycles} on the same host.");
    }

    private static async Task<SessionState> WaitForGuestFaultAsync(IAsyncEnumerator<AdapterResult<SessionEvent>> changes,
        Task<bool> observation, CancellationToken token)
    {
        while (await observation.WaitAsync(token).ConfigureAwait(false))
        {
            var item = Required(changes.Current);
            if (item is SessionStateChanged { State.Lifecycle: SessionLifecycle.Faulted } changed)
                return changed.State;
            observation = changes.MoveNextAsync().AsTask();
        }
        throw new InvalidOperationException("ViceSharp lost observation before reporting the isolated guest fault.");
    }

    private static async Task<ITimingPort.Observation> ReadClockAsync(PinnedEmulatorSession session, CancellationToken token)
    {
        if (!session.Connection.TryGetPort<ITimingPort>(ITimingPort.Capability, out var port))
            throw new InvalidOperationException("The binding did not advertise its observed CPU timing.");
        var state = session.InitialState;
        var clock = Required(await port.ObserveAsync(new(new(state.Identity, Guid.NewGuid(), "vice-sharp-probe", state.StateRevision),
            new("cpu")), token).ConfigureAwait(false));
        if (clock.SampledAt.TicksPerSecond != 985248 || clock.Cycles is null || clock.Phase is not null)
            throw new InvalidOperationException("ViceSharp did not return the observed C64 PAL clock sample.");
        return clock;
    }

    private static async Task VerifyLossAsync(string fixture, PinnedEmulatorSession session, CancellationToken token)
    {
        var before = Required(await session.Connection.GetStateAsync(token).ConfigureAwait(false));
        if (before.Lifecycle != SessionLifecycle.Connected || before.Execution != ExecutionStatus.Running ||
            !session.Connection.TryGetPort<IMemoryPort>(IMemoryPort.Capability, out _))
            throw new InvalidOperationException("The loss probe did not start from the connected running guest.");

        SessionState disconnected;
        await using (var events = session.Connection.ReadEventsAsync(before.Cursor, token).GetAsyncEnumerator(token))
        {
            var next = events.MoveNextAsync().AsTask();
            await File.WriteAllTextAsync(Path.Combine(fixture, "stop.request"), "stop the verification host", token).ConfigureAwait(false);
            if (!await next.ConfigureAwait(false) || events.Current is not SessionStateChanged { State: { } observed } ||
                observed.Lifecycle != SessionLifecycle.Disconnected || observed.Identity != before.Identity ||
                observed.StateRevision <= before.StateRevision || observed.Execution != ExecutionStatus.Unknown)
                throw new InvalidOperationException("The ViceSharp binding missed its scoped gRPC control loss.");
            disconnected = observed;
        }
        if (!disconnected.Capabilities.Items.IsEmpty || session.Connection.TryGetPort<IMemoryPort>(IMemoryPort.Capability, out _))
            throw new InvalidOperationException("The lost ViceSharp connection retained a capability.");

        await session.CloseAndReleaseAsync(Guid.NewGuid(), "vice-sharp-probe", token).ConfigureAwait(false);
        var released = await session.Connection.GetStateAsync(token).ConfigureAwait(false);
        if (!released.Succeeded || released.Value.Identity != before.Identity || released.Value.Lifecycle != SessionLifecycle.Closed ||
            !released.Value.Capabilities.Items.IsEmpty)
            throw new InvalidOperationException("The lost ViceSharp session did not release its connection.");
        Console.WriteLine($"ViceSharp gRPC loss {before.Identity.InstanceId:D} {before.Lifecycle}/{before.Execution} -> " +
            $"{disconnected.Lifecycle}/{disconnected.Execution}; capabilities withdrawn; connection released.");
    }
}
