using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using RetroIde.Application;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Workbench;
using static RetroIde.NativeTests.RemoteControlWorkflowTests;

namespace RetroIde.NativeTests;

internal static partial class LiveTargetPickerTests
{
    /// <summary>TEST-RETRO-002#verify-ac-target-presets; TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-002#verify-ac-build-launch.</summary>
    internal static async Task RunAsync(bool viceSharp, CancellationTokenSource finished, bool retryBuild = false)
    {
        try
        {
            var variable = viceSharp ? "RETRO_IDE_VICESHARP_TEST_ROOT" : "RETRO_IDE_VICE_TEST_ROOT";
            var fixture = Environment.GetEnvironmentVariable(variable)
                ?? throw new InvalidOperationException("The installed target picker fixture is required.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            var token = timeout.Token;
            var scratch = Directory.CreateTempSubdirectory("retro-ide-native-target-picker-");
            var nativeState = scratch.CreateSubdirectory("worker-state");
            if (!viceSharp)
                Environment.SetEnvironmentVariable("RETROIDE_VICE_STATE_ROOT", nativeState.FullName);

            try
            {
                var target = viceSharp ? "vice-sharp" : "vice";
                var (_, project, pin) = await LiveProviderConformance.InstallAsync(fixture, scratch,
                    target, viceSharp ? "1.0.0" : "3.10.0", token, selectForProject: false).ConfigureAwait(true);
                var receipt = await PrepareProjectAsync(fixture, project.Path, target, viceSharp, token).ConfigureAwait(true);
                if (retryBuild)
                    await RemoteControlBuildRetry.WriteProjectAsync(new DirectoryInfo(project.Path), RemoteControlBuildRetry.C64, token).ConfigureAwait(true);
                var state = await ExercisePickerAsync(scratch, project.Path, pin, receipt, retryBuild, token).ConfigureAwait(true);
                if (!viceSharp)
                {
                    using var process = await LiveViceConformanceTests.ObserveWorkerAsync(nativeState, state.Identity.InstanceId, token).ConfigureAwait(true);
                    Require(!process.HasExited, "The selected adapter-owned x64sc process did not survive desktop detach.");
                }
                Console.WriteLine($"RemoteControl selected {target} and activated {state.Identity.AdapterId} instance {state.Identity.InstanceId:D} with {state.Execution} execution.");
            }
            finally
            {
                await StopFixtureWorkersAsync(nativeState).ConfigureAwait(true);
                scratch.Delete(recursive: true);
            }
        }
        finally { finished.Cancel(); }
    }

    private static async Task<TargetReceipt> PrepareProjectAsync(string fixture, string project, string target, bool viceSharp, CancellationToken token)
    {
        var settings = Directory.CreateDirectory(Path.Combine(project, ".retroide"));
        var preset = await File.ReadAllBytesAsync(Path.Combine(fixture, target + ".json"), token).ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(project, "build.ps1"),
            "[IO.File]::WriteAllText('build-complete', 'fixture built')", token).ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(settings.FullName, "build.json"),
            """{"version":1,"executable":"pwsh","arguments":["-NoProfile","-NonInteractive","-File","build.ps1"]}""", token).ConfigureAwait(true);
        Guid? expected = null;
        if (viceSharp)
        {
            using var ready = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture, "ready.json"), token).ConfigureAwait(true));
            var instance = ready.RootElement.GetProperty("instanceId").GetString()!;
            Require(instance.StartsWith("emulator-", StringComparison.Ordinal), "The ViceSharp host identity is malformed.");
            expected = Guid.ParseExact(instance["emulator-".Length..], "N");
        }
        using var json = JsonDocument.Parse(preset);
        var neutral = ProjectLaunchPreset.Parse(json.RootElement) ?? throw new InvalidOperationException("The pinned target preset is invalid.");
        return new(target, neutral.AdapterId, expected, viceSharp);
    }

    private static async Task<SessionState> ExercisePickerAsync(DirectoryInfo data, string project, EmulatorBundleStore.Pin pin,
        TargetReceipt target, bool retryBuild, CancellationToken token)
    {
        var store = new WorkspaceExplorerStore(Path.Combine(data.FullName, "workspace.json"));
        await using var workbench = new WorkbenchSession(store, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
        var window = new WorkbenchWindow(workbench);
        window.Show();
        try
        {
            await OpenPickerProjectAsync(window, workbench, project, token).ConfigureAwait(true);
            await SelectTargetAsync(window, workbench, project, pin, target, token).ConfigureAwait(true);
            if (retryBuild)
            {
                await WaitAsync(() => workbench.View.StartDebuggingCommand.CanExecute(null), "enable the selected launch target", token)
                    .ConfigureAwait(true);
                await RemoteControlBuildRetry.VerifyAsync(window, workbench, new DirectoryInfo(project), RemoteControlBuildRetry.C64, token)
                    .ConfigureAwait(true);
            }
            var opened = await OpenSelectedAsync(window, workbench, project, target, build: retryBuild || !target.Attaches, token).ConfigureAwait(true);
            if (retryBuild)
            {
                var backend = window.TryGetPlatformHandle()?.HandleDescriptor
                    ?? throw new InvalidOperationException("The native retry did not use a platform window.");
                Console.WriteLine($"RemoteControl verified build retry on {backend} and opened the pinned {target.Id} instance {opened.Identity.InstanceId:D}.");
            }
            return opened;
        }
        finally { window.Close(); }
    }

    private static async Task OpenPickerProjectAsync(WorkbenchWindow window, WorkbenchSession workbench, string project, CancellationToken token)
    {
        Require(workbench.Layout.Focus("explorer"), "The native Project Explorer was unavailable.");
        workbench.ExplorerView.PickDirectoryAsync = _ => Task.FromResult<string?>(project);
        await ClickAsync(window, "workspace.open-project.toolbar", token).ConfigureAwait(true);
        await WaitAsync(() => workbench.Explorer.Roots.Count == 1, "register the native picker project", token).ConfigureAwait(true);
    }

    private static async Task SelectTargetAsync(WorkbenchWindow window, WorkbenchSession workbench, string project,
        EmulatorBundleStore.Pin pin, TargetReceipt target, CancellationToken token)
    {
        Require(workbench.Layout.Focus("emulators"), "The native Emulators pane was unavailable.");
        await ClickPaneActionAsync(window, "emulator.buckets.list.toolbar", token).ConfigureAwait(true);
        var selection = workbench.EmulatorsView;
        await WaitAsync(() => !selection.IsBusy, "load the native emulator catalog", token).ConfigureAwait(true);
        Require(selection.Installations.Any(item => item.Pin == pin), "The native catalog did not list the installed bundle.");
        Require(selection.LaunchPresets.Any(item => string.Equals(item.Id, target.Id, StringComparison.Ordinal)),
            $"The shipped native preset was unavailable: {selection.LastResult?.Code} {selection.LastResult?.Summary}.");
        var installation = selection.Installations.Single(item => item.Pin == pin);
        await PickAsync(window, "emulator.installed.items", installation, token).ConfigureAwait(true);
        await ClickPaneActionAsync(window, "emulator.project.select.toolbar", token).ConfigureAwait(true);
        await WaitAsync(() => !selection.IsBusy && selection.ActivePin == pin, "pin the selected emulator bundle", token).ConfigureAwait(true);

        var chosen = selection.LaunchPresets.Single(item => string.Equals(item.Id, target.Id, StringComparison.Ordinal));
        await PickAsync(window, "emulator.project.presets.items", chosen, token).ConfigureAwait(true);
        await ClickPaneActionAsync(window, "emulator.project.preset.use.toolbar", token).ConfigureAwait(true);
        await WaitAsync(() => !selection.IsBusy && selection.ActiveLaunchPreset?.Id == target.Id, "activate the selected launch preset", token)
            .ConfigureAwait(true);
        var active = ProjectLaunchCatalog.CaptureActive(project);
        Require(active?.Preset.Id == target.Id && active.Preset.AdapterId == target.Adapter,
            "The native preset picker persisted a different emulator target.");
    }

    private static async Task<SessionState> OpenSelectedAsync(WorkbenchWindow window, WorkbenchSession workbench,
        string project, TargetReceipt target, bool build, CancellationToken token, ExecutionStatus? expectedExecution = null)
    {
        var command = build ? workbench.View.StartDebuggingCommand : workbench.View.ReattachEmulatorCommand;
        var button = build ? "project.debug.start.toolbar" : "project.debug.reattach.toolbar";
        await ClickAsync(window, button, token).ConfigureAwait(true);
        var completion = command.ExecutionTask ?? throw new InvalidOperationException("The rendered emulator command did not dispatch.");
        await completion.WaitAsync(token).ConfigureAwait(true);
        var result = workbench.View.LastResult;
        Require(result is { Code: "ok" } && workbench.Layout.SelectedDocumentId == "emulation",
            $"The selected target did not open the Emulation tab: {result?.Code} {result?.Summary}");
        var state = result!.Data!.Value.GetProperty("session").Deserialize<SessionState>(WireJson.Options)!;
        Require(state.Identity.AdapterId == target.Adapter && state.Identity.BundleId == target.Id &&
            state.Identity.InstanceId != Guid.Empty && (target.Expected is null || state.Identity.InstanceId == target.Expected),
            "The picker opened a different backend or guest.");
        var expected = expectedExecution ?? (target.Attaches ? ExecutionStatus.Running : ExecutionStatus.Paused);
        Require(state.Execution == expected, $"The {target.Id} preset reported {state.Execution}; expected {expected}.");
        Require(File.Exists(Path.Combine(project, "build-complete")) == build,
            "The picker build and attach routes did not follow the selected preset.");
        var supportsRaw = target.Attaches || expected == ExecutionStatus.Paused;
        Require(state.Capabilities.Items.Any(capability => capability.Id == IMemoryPort.Capability) == supportsRaw &&
            state.Capabilities.Items.Any(capability => capability.Id == IRegisterPort.Capability) == supportsRaw,
            "The raw inspection ports did not match the selected backend's execution state.");
        await FindAsync(window, (TextBlock text) => text.Text?.Contains($"{state.Identity.InstanceId:D} · Connected", StringComparison.Ordinal) == true,
            token).ConfigureAwait(true);
        return state;
    }

    private static async Task PickAsync(Window window, string id, object value, CancellationToken token)
    {
        var combo = await FindAsync(window, (ComboBox control) => HasId(control, id), token).ConfigureAwait(true);
        combo.BringIntoView();
        Require(combo.Items.Contains(value), "The native picker did not render the requested choice.");
        combo.SetCurrentValue(ComboBox.SelectedItemProperty, value);
    }

    private static async Task ClickPaneActionAsync(Window window, string id, CancellationToken token)
    {
        var button = await FindAsync(window, (Button control) => HasId(control, id), token).ConfigureAwait(true);
        button.BringIntoView();
        await ClickAsync(window, id, token).ConfigureAwait(true);
    }

    private static bool HasId(Control control, string id) =>
        string.Equals(AutomationProperties.GetAutomationId(control), id, StringComparison.Ordinal);

    internal static async Task StopFixtureWorkersAsync(DirectoryInfo root)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var directory in root.EnumerateDirectories())
        {
            if (!Guid.TryParseExact(directory.Name, "N", out var id) || !File.Exists(Path.Combine(directory.FullName, "worker.json")))
                continue;
            using var process = await LiveViceConformanceTests.FindWorkerAsync(root, id, timeout.Token).ConfigureAwait(true);
            if (process is null)
                continue;
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(true);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record TargetReceipt(string Id, string Adapter, Guid? Expected, bool Attaches);
}
