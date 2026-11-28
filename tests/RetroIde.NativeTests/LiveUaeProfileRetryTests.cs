using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.RemoteControl.Protocol.V1;
using RetroIde.Application;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Workbench;
using static RetroIde.NativeTests.RemoteControlWorkflowTests;

namespace RetroIde.NativeTests;

internal static class LiveUaeProfileRetryTests
{
    private const string ProfileFile = "uae40.dev.json";

    /// <summary>TEST-RETRO-002#verify-ac-profile-contract; TEST-RETRO-002#verify-ac-build-launch.</summary>
    internal static async Task RunAsync(CancellationTokenSource finished)
    {
        var scratch = Directory.CreateTempSubdirectory("retro-ide-uae-profile-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var token = timeout.Token;
        try
        {
            var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
                ?? throw new InvalidOperationException("The installed UAE profile retry fixture is required.");
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            await LiveUaeWorkbenchTests.PrepareAsync(fixture, project, data, token).ConfigureAwait(true);
            var profile = await PrepareInvalidProfileAsync(fixture, project, token).ConfigureAwait(true);
            await ExerciseAsync(fixture, project, data, profile, token).ConfigureAwait(true);
        }
        finally
        {
            finished.Cancel();
            scratch.Delete(recursive: true);
        }
    }

    private static async Task<string> PrepareInvalidProfileAsync(string fixture, DirectoryInfo project, CancellationToken token)
    {
        var path = Path.Combine(project.FullName, ProfileFile);
        var profile = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, ProfileFile), token).ConfigureAwait(false))!;
        profile["devices"]![5] = "missing-audio";
        await File.WriteAllTextAsync(path, profile.ToJsonString(), token).ConfigureAwait(false);
        var connections = Path.Combine(fixture, "connection.json");
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(connections, token).ConfigureAwait(false))!;
        settings["profiles"]!["UAE40-v1"] = path.Replace('\\', '/');
        await File.WriteAllTextAsync(connections, settings.ToJsonString(), token).ConfigureAwait(false);
        return path;
    }

    private static async Task ExerciseAsync(string fixture, DirectoryInfo project, DirectoryInfo data, string profile, CancellationToken token)
    {
        var store = new WorkspaceExplorerStore(Path.Combine(data.FullName, "workspace.json"));
        await using var workbench = new WorkbenchSession(store, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
        var window = new WorkbenchWindow(workbench);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            Require(workbench.Layout.Focus("explorer"), "Project Explorer could not be focused.");
            workbench.ExplorerView.PickDirectoryAsync = _ => Task.FromResult<string?>(project.FullName);
            await ClickAsync(window, "workspace.open-project.toolbar", token).ConfigureAwait(true);
            var source = await OpenProfileAsync(window, workbench, token).ConfigureAwait(true);
            var rejected = await StartAsync(window, workbench, token).ConfigureAwait(true);
            var instances = Path.Combine(fixture, "host-state", "instances");
            Require(!Directory.Exists(instances) || !Directory.EnumerateDirectories(instances).Any(),
                $"The rejected profile allocated an instance at the native control host ({rejected.Code}).");
            Require(rejected.Code == AdapterErrorCodes.InvalidArgument &&
                rejected.Summary.Contains("devices[5]", StringComparison.Ordinal) &&
                ReferenceEquals(workbench.Layout.CurrentSource, source),
                $"The invalid profile did not report its mandatory device in the originating editor: {rejected.Code} {rejected.Summary}");
            Console.WriteLine("RemoteControl rejected the missing UAE40 audio device before the host created an instance.");

            await ReplaceAsync(window, source, "missing-audio", "audio", token).ConfigureAwait(true);
            Require((await File.ReadAllTextAsync(profile, token).ConfigureAwait(true)).Contains("\"audio\"", StringComparison.Ordinal),
                "The editor did not save the restored UAE40 device.");
            var started = await StartAsync(window, workbench, token).ConfigureAwait(true);
            Require(started.Code == "ok" && workbench.Layout.SelectedDocumentId == "emulation",
                $"The corrected native profile did not reach Emulation: {started.Code} {started.Summary}");
            var state = started.Data!.Value.GetProperty("session");
            var instance = state.GetProperty("identity").GetProperty("instanceId").GetGuid();
            Require(state.GetProperty("execution").GetInt32() == (int)ExecutionStatus.Running,
                "The corrected native profile did not boot a running guest.");
            Console.WriteLine($"RemoteControl corrected the saved UAE40 profile and booted instance {instance:D} in the same workbench.");
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        }
    }

    private static async Task<DocumentViewModel> OpenProfileAsync(WorkbenchWindow window, WorkbenchSession workbench, CancellationToken token)
    {
        await WaitAsync(() => workbench.ExplorerView.TreeRoots.Count == 1, "register the profile project", token).ConfigureAwait(true);
        var root = workbench.ExplorerView.TreeRoots.Single();
        var row = await FindAsync(window, (TreeViewItem item) => ReferenceEquals(item.DataContext, root), token).ConfigureAwait(true);
        await WaitAsync(() => row.IsLoaded, "load the native Explorer root row", token).ConfigureAwait(true);
        row.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        await WaitAsync(() => root.IsExpanded && root.Children.Any(IsProfile), "show the UAE40 profile in Project Explorer", token)
            .ConfigureAwait(true);
        return await ActivateAsync(window, workbench, root.Children.Single(IsProfile), token).ConfigureAwait(true);
    }

    private static bool IsProfile(ExplorerTreeNode node) =>
        string.Equals(node.Address?.RelativePath, ProfileFile, StringComparison.Ordinal);

    private static async Task ReplaceAsync(WorkbenchWindow window, DocumentViewModel source, string oldValue, string newValue, CancellationToken token)
    {
        var editor = await EditorAsync(window, source, token).ConfigureAwait(true);
        var offset = editor.Text.IndexOf(oldValue, StringComparison.Ordinal);
        Require(offset >= 0, "The expected profile value was missing from the editor.");
        editor.Select(offset, oldValue.Length);
        Require(editor.TextArea.Focus(), "The native profile editor was not focused.");
        await SendAsync(window, [new RemoteInputEvent { Kind = RemoteInputKind.Text, Text = newValue }]).ConfigureAwait(true);
        await WaitAsync(() => source.IsDirty, "edit the UAE40 profile", token).ConfigureAwait(true);
        await ClickAsync(window, "document.save.toolbar", token).ConfigureAwait(true);
        await WaitAsync(() => !source.IsDirty, "save the corrected UAE40 profile", token).ConfigureAwait(true);
    }

    private static async Task<OperationResult> StartAsync(WorkbenchWindow window, WorkbenchSession workbench, CancellationToken token)
    {
        var command = workbench.View.StartDebuggingCommand;
        await WaitAsync(() => command.CanExecute(null), "enable the installed UAE launch action", token).ConfigureAwait(true);
        await ClickAsync(window, "project.debug.start.toolbar", token).ConfigureAwait(true);
        await command.ExecutionTask!.WaitAsync(token).ConfigureAwait(true);
        return workbench.View.LastResult ?? throw new InvalidOperationException("The UAE launch did not return a result.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
