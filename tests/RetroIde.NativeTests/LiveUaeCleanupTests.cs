using System.Text.Json;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using static RetroIde.NativeTests.LiveProviderConformance;

namespace RetroIde.NativeTests;

internal static class LiveUaeCleanupTests
{
    /// <summary>TEST-RETRO-002#verify-ac-session-controls. Confirm the installed binding stops a rejected launch and preserves an attached instance.</summary>
    internal static async Task RunAsync()
    {
        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
            ?? throw new InvalidOperationException("The pinned UAE bundle fixture root is required.");
        var scratch = Directory.CreateTempSubdirectory("retro-ide-live-uae-abort-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        try
        {
            var (workspace, project, pin) = await InstallAsync(fixture, scratch, "uae", "1.0.0", token).ConfigureAwait(false);
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "uae.json"), token).ConfigureAwait(false));
            var parsed = ProjectLaunchPreset.Parse(settings.RootElement)
                ?? throw new InvalidOperationException("The shipped UAE preset is invalid.");
            await using var launched = Required(await workspace.OpenCapturedAsync(project, pin, parsed.Plan, token).ConfigureAwait(false));
            var identity = launched.InitialState.Identity;
            var attach = parsed.Plan with { Connection = new EmulatorConnection.Attach("uaeControlHostEndpoint", identity) };
            await using (var attached = Required(await workspace.OpenCapturedAsync(project, pin, attach, token).ConfigureAwait(false)))
            {
                var disposition = (IProvisionalEmulatorLaunch)attached.Connection;
                var denied = await disposition.AbortLaunchAsync(new(identity, Guid.NewGuid(), "uae-probe"), token).ConfigureAwait(false);
                if (denied.Succeeded || !string.Equals(denied.Error.Code, AdapterErrorCodes.Incompatible, StringComparison.Ordinal))
                    throw new InvalidOperationException("An attached UAE session was able to stop a pre-existing worker.");
                await attached.CloseAndReleaseAsync(Guid.NewGuid(), "uae-probe", token).ConfigureAwait(false);
            }
            var state = Required(await launched.Control.ReadAsync(token).ConfigureAwait(false));
            if (state.Execution != ExecutionStatus.Running)
                throw new InvalidOperationException("A UAE attach rejection disturbed its original native worker.");
            if (!await launched.AbortLaunchAndReleaseAsync(Guid.NewGuid(), "uae-probe", token).ConfigureAwait(false))
                throw new InvalidOperationException("The UAE host did not confirm exit of the unadopted launch.");
            Console.WriteLine($"UAE worker {identity.InstanceId:D} remained running through attach rejection and stopped on owner abort.");
        }
        finally { scratch.Delete(recursive: true); }
    }
}
