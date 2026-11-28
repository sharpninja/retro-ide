using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Workbench;

namespace RetroIde.NativeTests;

internal static partial class LiveTargetPickerTests
{
    /// <summary>TEST-RETRO-002#verify-ac-target-presets; TEST-RETRO-002#verify-ac-session-controls.</summary>
    internal static async Task RunTargetSwitchAsync(CancellationTokenSource finished)
    {
        var uaePath = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
            ?? throw new InvalidOperationException("The installed UAE target fixture is required.");
        var vicePath = Environment.GetEnvironmentVariable("RETRO_IDE_VICE_TEST_ROOT")
            ?? throw new InvalidOperationException("The installed VICE target fixture is required.");
        var sharpPath = Environment.GetEnvironmentVariable("RETRO_IDE_VICESHARP_TEST_ROOT")
            ?? throw new InvalidOperationException("The installed ViceSharp target fixture is required.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(95));
        var token = timeout.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-native-switch-");
        var workerState = scratch.CreateSubdirectory("worker-state");
        Environment.SetEnvironmentVariable("RETROIDE_VICE_STATE_ROOT", workerState.FullName);
        try
        {
            var (_, _, uaePin) = await LiveProviderConformance.InstallAsync(uaePath, scratch,
                "uae", "1.0.0", token, selectForProject: false).ConfigureAwait(true);
            var (_, project, vicePin) = await LiveProviderConformance.InstallAsync(vicePath, scratch,
                "vice", "3.10.0", token, selectForProject: false).ConfigureAwait(true);
            var (_, _, sharpPin) = await LiveProviderConformance.InstallAsync(sharpPath, scratch,
                "vice-sharp", "1.0.0", token, selectForProject: false).ConfigureAwait(true);
            var vice = await PrepareProjectAsync(vicePath, project.Path, "vice", viceSharp: false, token).ConfigureAwait(true);
            var sharp = await PrepareProjectAsync(sharpPath, project.Path, "vice-sharp", viceSharp: true, token).ConfigureAwait(true);
            var uae = new InstalledTarget(uaePin, new("uae", "uae-developer", Expected: null, Attaches: false));
            var profile = LiveUaeProfileRetryTests.ProfileFile;
            File.Copy(Path.Combine(uaePath, profile), Path.Combine(project.Path, profile));
            await DriveSwitchAsync(scratch, workerState, project.Path, uae, new(vicePin, vice), new(sharpPin, sharp), token)
                .ConfigureAwait(true);
        }
        finally
        {
            try
            {
                await StopFixtureWorkersAsync(workerState).ConfigureAwait(true);
                scratch.Delete(recursive: true);
            }
            finally { finished.Cancel(); }
        }
    }

    private static async Task DriveSwitchAsync(DirectoryInfo data, DirectoryInfo workerState, string project,
        InstalledTarget uae, InstalledTarget vice, InstalledTarget sharp, CancellationToken token)
    {
        var store = new WorkspaceExplorerStore(Path.Combine(data.FullName, "workspace.json"));
        await using var workbench = new WorkbenchSession(store, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
        var window = new WorkbenchWindow(workbench);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            await OpenPickerProjectAsync(window, workbench, project, token).ConfigureAwait(true);
            var profile = await OpenUaeAsync().ConfigureAwait(true);
            var first = await ActivateAsync(vice, build: true).ConfigureAwait(true);
            using var original = await LiveViceConformanceTests.ObserveWorkerAsync(workerState, first.Identity.InstanceId, token).ConfigureAwait(true);
            File.Delete(Path.Combine(project, "build-complete"));

            var attached = await ActivateAsync(sharp, build: false).ConfigureAwait(true);
            Require(!original.HasExited, "Attaching to ViceSharp terminated the original VICE worker.");
            var again = await ActivateAsync(vice, build: true).ConfigureAwait(true);
            Require(again.Identity != first.Identity && !original.HasExited,
                "Switching back to VICE did not create an independent session alongside the original.");
            Require(ReferenceEquals(profile, await OpenUaeAsync().ConfigureAwait(true)) && !original.HasExited,
                "Returning to UAE did not retain its original profile editor and the existing VICE worker.");
            Console.WriteLine($"RemoteControl switched UAE profile -> VICE {first.Identity.InstanceId:D} -> ViceSharp {attached.Identity.InstanceId:D} -> VICE {again.Identity.InstanceId:D} -> same UAE profile in one workbench. Both VICE guests were Running and the original survived.");
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        }

        async Task<SessionState> ActivateAsync(InstalledTarget target, bool build)
        {
            await SelectTargetAsync(window, workbench, project, target.Pin, target.Receipt, token).ConfigureAwait(true);
            return await OpenSelectedAsync(window, workbench, project, target.Receipt, build, token).ConfigureAwait(true);
        }

        async Task<DocumentViewModel> OpenUaeAsync()
        {
            await SelectTargetAsync(window, workbench, project, uae.Pin, uae.Receipt, token).ConfigureAwait(true);
            return await LiveUaeProfileRetryTests.OpenProfileAsync(window, workbench, token).ConfigureAwait(true);
        }
    }

    private sealed record InstalledTarget(EmulatorBundleStore.Pin Pin, TargetReceipt Receipt);
}
