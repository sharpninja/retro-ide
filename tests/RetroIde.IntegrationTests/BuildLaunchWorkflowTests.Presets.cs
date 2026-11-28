using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RetroIde.Application.Workspaces;
using RetroIde.Testing;
using RetroIde.Workbench;
using Xunit;
using Connection = RetroIde.IntegrationTests.GitWorkspaceStateTests.WorkspaceConnection;

namespace RetroIde.IntegrationTests;

public sealed partial class BuildLaunchWorkflowTests
{
    /// <summary>TEST-RETRO-002#verify-ac-target-presets. Offers the shipped templates and a neutral fourth provider through both clients.</summary>
    [AvaloniaFact]
    public async Task A_project_can_select_a_shipped_or_external_preset_and_rejects_stale_changes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-preset-catalog-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            var presets = project.CreateSubdirectory(".retroide/presets");
            var extra = await WriteExtraPresetAsync(presets, token);
            var state = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
            await using var workbench = new WorkbenchSession(state, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
            await using var http = await Connection.ConnectAsync(workbench, token);
            var projectId = await OpenProjectAsync(http, project);
            await using var stdio = await http.ConnectStdioAsync(Path.Combine(scratch.FullName, "attach.json"), shareGrant: true);
            Dictionary<string, object?> query = new(StringComparer.Ordinal) { ["rootId"] = projectId };
            var fromHttp = await http.CallAsync("emulator_list_launch_presets", query);
            var fromStdio = await http.CallAsync("emulator_list_launch_presets", query, stdio);
            Assert.True(string.Equals(fromHttp.GetProperty("code").GetString(), "ok", StringComparison.Ordinal), fromHttp.GetRawText());
            Assert.True(string.Equals(fromStdio.GetProperty("code").GetString(), "ok", StringComparison.Ordinal), fromStdio.GetRawText());
            var coldCatalog = fromHttp.GetProperty("data");
            Assert.Equal(JsonValueKind.Null, coldCatalog.GetProperty("activePreset").ValueKind);
            Assert.Equal(JsonValueKind.Null, coldCatalog.GetProperty("activeRevision").ValueKind);
            Assert.True(JsonElement.DeepEquals(coldCatalog, fromStdio.GetProperty("data")));
            var choices = coldCatalog.GetProperty("presets");
            Assert.Equal(new[] { "fourth", "uae", "vice", "vice-sharp" }, choices.EnumerateArray().Select(item => item.GetProperty("id").GetString()),
                StringComparer.Ordinal);
            Assert.Equal(choices.GetRawText(), fromStdio.GetProperty("data").GetProperty("presets").GetRawText(), StringComparer.Ordinal);

            var select = await BuildArgumentsAsync(http, projectId);
            select["presetId"] = "fourth";
            select["expectedRevision"] = null;
            var selected = await http.CallAsync("emulator_use_launch_preset", select, stdio);
            Assert.True(string.Equals(selected.GetProperty("code").GetString(), "ok", StringComparison.Ordinal), selected.GetRawText());
            var path = Path.Combine(project.FullName, ".retroide", "launch.json");
            Assert.Equal(extra, await File.ReadAllTextAsync(path, token), StringComparer.Ordinal);
            select = await BuildArgumentsAsync(http, projectId);
            select["presetId"] = "vice";
            select["expectedRevision"] = null;
            var stale = await http.CallAsync("emulator_use_launch_preset", select);
            Assert.Equal("revision_conflict", stale.GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.Equal(extra, await File.ReadAllTextAsync(path, token), StringComparer.Ordinal);

            select["expectedRevision"] = selected.GetProperty("data").GetProperty("activeRevision").GetString();
            var switched = await http.CallAsync("emulator_use_launch_preset", select);
            Assert.Equal("ok", switched.GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.Equal("vice", ProjectLaunchCatalog.CaptureActive(project.FullName)?.Preset.Id, StringComparer.Ordinal);
            await VerifyWorkbenchPresetAsync(workbench, project, token);
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task<string> WriteExtraPresetAsync(DirectoryInfo presets, CancellationToken token)
    {
        var extra = JsonSerializer.Serialize(new
        {
            version = 1, id = "fourth", label = "Fourth provider", machine = new { id = "Custom" },
            connection = new
            {
                adapter = "fourth-adapter", mode = "attach", endpointSetting = "externalHost",
                bundle = new { bucket = "community", id = "fourth" },
                settings = new { payload = "kept by the provider" },
            },
        });
        await File.WriteAllTextAsync(Path.Combine(presets.FullName, "fourth.json"), extra, token).ConfigureAwait(false);
        return extra;
    }

    private static async Task VerifyWorkbenchPresetAsync(WorkbenchSession workbench, DirectoryInfo project, CancellationToken token)
    {
        var window = new WorkbenchWindow(workbench);
        window.Show();
        try
        {
            workbench.View.FocusTarget = "emulators";
            await workbench.View.FocusCommand.ExecuteAsync(null).ConfigureAwait(true);
            await workbench.EmulatorsView.ReloadCommand.ExecuteAsync(null).ConfigureAwait(true);
            while (workbench.EmulatorsView.IsBusy)
                await Task.Delay(25, token).ConfigureAwait(true);
            Assert.Equal("vice", workbench.EmulatorsView.ActiveLaunchPreset?.Id, StringComparer.Ordinal);
            var picker = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>(), control =>
                string.Equals(AutomationProperties.GetAutomationId(control), "emulator.project.presets.items", StringComparison.Ordinal));
            picker.SelectedItem = Assert.Single(workbench.EmulatorsView.LaunchPresets,
                preset => string.Equals(preset.Id, "uae", StringComparison.Ordinal));
            var action = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                string.Equals(AutomationProperties.GetAutomationId(button), "emulator.project.preset.use.toolbar", StringComparison.Ordinal));
            action.BringIntoView();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            await WorkbenchRemoteControl.ClickAsync(window, "emulator.project.preset.use.toolbar").WaitAsync(token).ConfigureAwait(true);
            while (workbench.EmulatorsView.IsBusy)
                await Task.Delay(25, token).ConfigureAwait(true);
            Assert.Equal("uae", workbench.EmulatorsView.ActiveLaunchPreset?.Id, StringComparer.Ordinal);
            Assert.Equal("uae", ProjectLaunchCatalog.CaptureActive(project.FullName)?.Preset.Id, StringComparer.Ordinal);
        }
        finally { window.Close(); }
    }
}
