using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Testing;
using RetroIde.Workbench;

namespace RetroIde.NativeTests;

internal static partial class LiveUaeWorkbenchTests
{
    /// <summary>TEST-RETRO-002#verify-ac-build-launch; TEST-RETRO-010#ac-test-session-contract.</summary>
    internal static async Task RunAsync(CancellationTokenSource finished)
    {
        try
        {
            var receipt = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
                ?? throw new InvalidOperationException("The live UAE fixture root is required.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            var token = timeout.Token;
            var scratch = Directory.CreateTempSubdirectory("retro-ide-uae-native-");
            try
            {
                var project = scratch.CreateSubdirectory("project");
                var data = scratch.CreateSubdirectory("data");
                var (preset, _) = await PrepareAsync(receipt, project, data, token).ConfigureAwait(true);
                await RemoteControlBuildRetry.WriteProjectAsync(project, RemoteControlBuildRetry.M68k, token).ConfigureAwait(true);
                var store = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
                var launch = await OpenNativeSessionAsync(store, data, project, reattach: false, token).ConfigureAwait(true);
                await PrepareAttachAsync(preset, project, launch, token).ConfigureAwait(true);
                var buildMarker = Path.Combine(project.FullName, "build-complete");
                if (!File.Exists(buildMarker))
                    throw new InvalidOperationException("The native Start Debugging route did not complete its build.");
                File.Delete(buildMarker);
                var attached = await OpenNativeSessionAsync(store, data, project, reattach: true, token).ConfigureAwait(true);
                if (attached != launch)
                    throw new InvalidOperationException("The second workbench did not reattach to the original UAE instance.");
                if (File.Exists(buildMarker))
                    throw new InvalidOperationException("Reattaching to the live UAE guest ran the project build again.");
                Console.WriteLine($"RemoteControl opened UAE instance {attached:D}, closed the workbench, and reattached using the installed bundle.");
            }
            finally { scratch.Delete(recursive: true); }
        }
        finally { finished.Cancel(); }
    }

    internal static async Task<(JsonObject Preset, EmulatorBundleStore.Pin Pin)> PrepareAsync(
        string receipt, DirectoryInfo project, DirectoryInfo data, CancellationToken token)
    {
        var runtime = RuntimeInformation.RuntimeIdentifier;
        var bundle = new EmulatorBundleStore(Path.Combine(data.FullName, "emulators"));
        var revision = (await File.ReadAllTextAsync(Path.Combine(receipt, "commit.txt"), token).ConfigureAwait(false)).Trim();
        var pin = new EmulatorBundleStore.Pin("official", "uae", "1.0.0", revision);
        var manifest = await File.ReadAllBytesAsync(Path.Combine(receipt, "manifest.json"), token).ConfigureAwait(false);
        using var zip = File.OpenRead(Path.Combine(receipt, "bundle.zip"));
        await bundle.InstallAsync(pin, runtime, AdapterContract.CurrentVersion, manifest, zip, token).ConfigureAwait(false);
        var selection = new EmulatorProjectSelectionStore(project.FullName, Path.Combine(data.FullName, "emulators"), bundle);
        await selection.SelectAsync(pin, runtime, AdapterContract.CurrentVersion, token).ConfigureAwait(false);

        var settings = Path.Combine(project.FullName, ".retroide");
        await File.WriteAllTextAsync(Path.Combine(project.FullName, "build.ps1"),
            "[IO.File]::WriteAllText('build-complete', 'fixture built')", token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(settings, "build.json"), JsonSerializer.Serialize(new
        {
            version = 1,
            executable = "pwsh",
            arguments = new[] { "-NoProfile", "-NonInteractive", "-File", "build.ps1" },
        }), token).ConfigureAwait(false);
        var preset = await File.ReadAllTextAsync(Path.Combine(receipt, "uae.json"), token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(settings, "launch.json"), preset, token).ConfigureAwait(false);
        return (JsonNode.Parse(preset)!.AsObject(), pin);
    }

    private static async Task<Guid> OpenNativeSessionAsync(WorkspaceExplorerStore store, DirectoryInfo data, DirectoryInfo project,
        bool reattach, CancellationToken token)
    {
        await using var workbench = new WorkbenchSession(store, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
        var window = new WorkbenchWindow(workbench);
        window.Show();
        try
        {
            if (!workbench.Explorer.Roots.Any(root => root.Kind == WorkspaceExplorer.RootKind.Project))
            {
                if (!workbench.Layout.Focus("explorer"))
                    throw new InvalidOperationException("Unable to focus Project Explorer.");
                workbench.ExplorerView.PickDirectoryAsync = _ => Task.FromResult<string?>(project.FullName);
                await RemoteControlWorkflowTests.ClickAsync(window, "workspace.open-project.toolbar", token).ConfigureAwait(true);
            }

            var operation = reattach ? workbench.View.ReattachEmulatorCommand : workbench.View.StartDebuggingCommand;
            while (!operation.CanExecute(null))
                await Task.Delay(25, token).ConfigureAwait(true);
            if (!reattach)
                await RemoteControlBuildRetry.VerifyAsync(window, workbench, project, RemoteControlBuildRetry.M68k, token).ConfigureAwait(true);
            var requested = new TaskCompletionSource<ViewCommandRequested>(TaskCreationOptions.RunContinuationsAsynchronously);
            var command = reattach ? "project.debug.reattach" : "project.debug.start";
            workbench.View.CommandRequested += (_, request) =>
            {
                if (string.Equals(request.CommandId, command, StringComparison.Ordinal))
                    requested.TrySetResult(request);
            };
            await WorkbenchRemoteControl.ClickAsync(window, $"{command}.toolbar").ConfigureAwait(true);
            var dispatched = await requested.Task.WaitAsync(token).ConfigureAwait(true);
            var completion = dispatched.Completion
                ?? throw new InvalidOperationException("The native command did not acquire its registered dispatcher.");
            await completion.WaitAsync(token).ConfigureAwait(true);
            var result = workbench.View.LastResult;
            if (result is null || !string.Equals(result.Code, "ok", StringComparison.Ordinal) ||
                !string.Equals(workbench.Layout.SelectedDocumentId, "emulation", StringComparison.Ordinal))
                throw new InvalidOperationException($"Start Debugging failed with {result?.Code}: {result?.Summary}");

            var state = result.Data!.Value.GetProperty("session");
            if (state.GetProperty("execution").GetInt32() != (int)ExecutionStatus.Running)
                throw new InvalidOperationException("The installed UAE binding did not report a running guest.");
            return state.GetProperty("identity").GetProperty("instanceId").GetGuid();
        }
        finally { window.Close(); }
    }

    internal static Task PrepareAttachAsync(JsonObject preset, DirectoryInfo project, Guid instance, CancellationToken token)
    {
        var connection = preset["connection"]!.AsObject();
        connection["mode"] = "attach";
        connection["settings"] = new JsonObject { ["instanceId"] = instance.ToString("D") };
        return File.WriteAllTextAsync(Path.Combine(project.FullName, ".retroide", "launch.json"), preset.ToJsonString(), token);
    }
}
