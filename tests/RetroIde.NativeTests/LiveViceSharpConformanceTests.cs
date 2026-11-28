using System.Text.Json;
using Microsoft.Extensions.Logging;
using RetroIde.Application.Emulators;
using RetroIde.Emulation;
using static RetroIde.NativeTests.LiveProviderConformance;

namespace RetroIde.NativeTests;

internal static class LiveViceSharpConformanceTests
{
    /// <summary>TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-002#verify-ac-capability-negotiation; TEST-RETRO-017#ac-test-machine-descriptor-contract.</summary>
    internal static async Task RunAsync()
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
            await VerifyLossAsync(fixture, reopened, token).ConfigureAwait(false);
            Console.WriteLine($"ViceSharp instance {identity.InstanceId:D} passed gRPC reattach, bounded raw reads, registers, clock and control loss.");
        }
        finally { scratch.Delete(recursive: true); }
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
        await using var events = session.Connection.ReadEventsAsync(session.InitialState.Cursor, token).GetAsyncEnumerator(token);
        var next = events.MoveNextAsync().AsTask();
        await File.WriteAllTextAsync(Path.Combine(fixture, "stop.request"), "stop the verification host", token).ConfigureAwait(false);
        if (!await next.ConfigureAwait(false) || events.Current is not SessionStateChanged { State.Lifecycle: SessionLifecycle.Disconnected })
            throw new InvalidOperationException("The ViceSharp binding missed its gRPC control loss.");
        if (session.Connection.TryGetPort<IMemoryPort>(IMemoryPort.Capability, out _))
            throw new InvalidOperationException("The lost ViceSharp connection retained its memory capability.");
    }
}
