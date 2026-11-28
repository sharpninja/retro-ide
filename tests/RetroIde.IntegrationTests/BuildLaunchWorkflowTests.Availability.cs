using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Testing;
using RetroIde.Workbench;
using Xunit;
using Connection = RetroIde.IntegrationTests.GitWorkspaceStateTests.WorkspaceConnection;

namespace RetroIde.IntegrationTests;

public sealed partial class BuildLaunchWorkflowTests
{
    /// <summary>TEST-RETRO-007#ac-test-command-availability. Both Project surfaces use the current pinned preset and adapter mode.</summary>
    [AvaloniaFact]
    public async Task Project_menu_and_toolbar_track_configuration_pin_and_adapter_mode()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-project-commands-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            var (_, pin) = await InstallLaunchFixtureAsync(data.FullName, token);
            await WriteLaunchProjectAsync(project, "[IO.File]::WriteAllText('build-complete', 'built')", token);
            var path = Path.Combine(project.FullName, ".retroide", "launch.json");
            var launch = await File.ReadAllTextAsync(path, token);
            File.Delete(path);

            var settings = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
            await using var workbench = new WorkbenchSession(settings, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
            await using var http = await Connection.ConnectAsync(workbench, token);
            var window = new WorkbenchWindow(workbench);
            window.Show();
            try
            {
                var projectId = await OpenProjectAsync(http, project);
                var surface = FindProjectCommands(window);
                await WaitForAvailabilityAsync(surface, canStart: false, canReattach: false, token);

                await File.WriteAllTextAsync(path, launch, token);
                await WaitForAvailabilityAsync(surface, canStart: false, canReattach: false, token);
                await SelectFixturePinAsync(http, projectId, pin);
                await WaitForAvailabilityAsync(surface, canStart: true, canReattach: false, token);

                await File.WriteAllTextAsync(path, launch.Replace("\"mode\":\"launch\"", "\"mode\":\"attach\",\"endpointSetting\":\"fixture-host\"", StringComparison.Ordinal), token);
                await WaitForAvailabilityAsync(surface, canStart: false, canReattach: false, token);
                var dispatched = workbench.Controller.DispatchCount;
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    WorkbenchRemoteControl.ClickAsync(window, "project.debug.start.toolbar"));
                await workbench.View.ReattachEmulatorCommand.ExecuteAsync(null);
                Assert.Equal(dispatched, workbench.Controller.DispatchCount);
                var result = await http.CallAsync("project_start_debugging", await BuildArgumentsAsync(http, projectId));
                Assert.Equal(AdapterErrorCodes.Unsupported, result.GetProperty("code").GetString(), StringComparer.Ordinal);
                Assert.False(File.Exists(Path.Combine(project.FullName, "build-complete")));
                Assert.False(File.Exists(Path.Combine(project.FullName, "adapter-started")));
            }
            finally { window.Close(); }
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static (MenuItem Build, MenuItem Start, MenuItem Reattach, Button BuildButton, Button StartButton, Button ReattachButton)
        FindProjectCommands(WorkbenchWindow window)
    {
        var menu = Assert.Single(window.GetVisualDescendants().OfType<Menu>());
        var items = menu.Items.OfType<MenuItem>().SelectMany(parent => parent.Items.OfType<MenuItem>()).ToArray();
        var buttons = window.GetVisualDescendants().OfType<Button>().ToArray();
        MenuItem Item(string id) => Assert.Single(items, item => string.Equals(AutomationProperties.GetAutomationId(item), id + ".menu", StringComparison.Ordinal));
        Button Button(string id) => Assert.Single(buttons, item => string.Equals(AutomationProperties.GetAutomationId(item), id + ".toolbar", StringComparison.Ordinal));
        return (Item("project.build"), Item("project.debug.start"), Item("project.debug.reattach"),
            Button("project.build"), Button("project.debug.start"), Button("project.debug.reattach"));
    }

    private static void OpenBuildMenu(WorkbenchWindow window, MenuItem build)
    {
        var menu = Assert.Single(window.GetVisualDescendants().OfType<Menu>());
        var project = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.Items.Contains(build));
        project.IsSubMenuOpen = true;
    }

    private static async Task WaitForAvailabilityAsync(
        (MenuItem Build, MenuItem Start, MenuItem Reattach, Button BuildButton, Button StartButton, Button ReattachButton) surface,
        bool canStart, bool canReattach, CancellationToken token)
    {
        static bool Available(MenuItem item) => item.Command?.CanExecute(item.CommandParameter) is true;
        var until = DateTimeOffset.UtcNow.AddSeconds(4);
        while (DateTimeOffset.UtcNow < until && !Matches())
            await Task.Delay(35, token);
        Assert.True(Matches(), $"Expected Build, start={canStart}, reattach={canReattach} on both surfaces. " +
            $"Menu {Available(surface.Build)}/{Available(surface.Start)}/{Available(surface.Reattach)}. " +
            $"Toolbar {surface.BuildButton.IsEffectivelyEnabled}/{surface.StartButton.IsEffectivelyEnabled}/{surface.ReattachButton.IsEffectivelyEnabled}.");

        bool Matches() => Available(surface.Build) && surface.BuildButton.IsEffectivelyEnabled &&
            Available(surface.Start) == canStart && surface.StartButton.IsEffectivelyEnabled == canStart &&
            Available(surface.Reattach) == canReattach && surface.ReattachButton.IsEffectivelyEnabled == canReattach;
    }
}
