using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using ModelContextProtocol.Client;
using RetroIde.Application.Workspaces;
using RetroIde.Mcp;
using RetroIde.Testing;
using RetroIde.Workbench;
using Xunit;
using Connection = RetroIde.IntegrationTests.GitWorkspaceStateTests.WorkspaceConnection;

namespace RetroIde.IntegrationTests;

/// <summary>Verifies the workbench build and debug-launch commands through the live dispatcher.</summary>
public sealed partial class BuildLaunchWorkflowTests
{
    /// <summary>TEST-RETRO-002#verify-ac-build-launch. Build alone uses the captured project and keeps the selected document.</summary>
    [AvaloniaFact]
    public async Task Build_project_runs_the_configured_build_without_selecting_emulation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var project = Directory.CreateTempSubdirectory("retro-ide-build-");
        try
        {
            await WriteBuildAsync(project, "[IO.File]::WriteAllText('build-receipt.txt', 'configured project built')", token);

            await using var workbench = new WorkbenchSession(Guid.NewGuid());
            await using var host = await LoopbackMcpHost.StartAsync(workbench.Registry, workbench.Controller, workbench.View.Address, token);
            var attachment = host.CreateAttachment("build-workflow-test", canMutate: true);
            using var http = attachment.CreateHttpClient();
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new()
            {
                Endpoint = attachment.Endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
            }, http), cancellationToken: token);

            var initial = await client.CallToolAsync("workbench_get_context", cancellationToken: token);
            var opened = await client.CallToolAsync("workspace_open_root", new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["context"] = initial.StructuredContent!.Value.GetProperty("context"),
                ["path"] = project.FullName.Replace('\\', '/'),
                ["kind"] = "project",
            }, cancellationToken: token);
            var root = opened.StructuredContent!.Value;
            Assert.Equal("ok", root.GetProperty("code").GetString());
            var rootId = root.GetProperty("data").GetProperty("id").GetGuid();
            var document = workbench.Layout.SelectedDocumentId;

            var tools = await client.ListToolsAsync(cancellationToken: token);
            Assert.Contains(tools, tool => string.Equals(tool.Name, "project_build", StringComparison.Ordinal));
            var build = await client.CallToolAsync("project_build", new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["context"] = root.GetProperty("context"),
                ["rootId"] = rootId,
            }, cancellationToken: token);
            var result = build.StructuredContent!.Value;
            Assert.Equal("ok", result.GetProperty("code").GetString());
            Assert.Equal(rootId, result.GetProperty("data").GetProperty("rootId").GetGuid());
            Assert.Equal("configured project built",
                await File.ReadAllTextAsync(Path.Combine(project.FullName, "build-receipt.txt"), token));
            Assert.Equal(document, workbench.Layout.SelectedDocumentId);
        }
        finally { project.Delete(recursive: true); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-build-launch. A failed build returns a source diagnostic and keeps the current document.</summary>
    [AvaloniaFact]
    public async Task Failed_build_includes_the_project_source_diagnostic()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var project = Directory.CreateTempSubdirectory("retro-ide-build-failure-");
        try
        {
            var source = project.CreateSubdirectory("src");
            await File.WriteAllTextAsync(Path.Combine(source.FullName, "main.asm"), "bad opcode", token);
            await WriteBuildAsync(project, "[Console]::Error.WriteLine('src/main.asm(4,7): error B100: Unknown opcode'); exit 7", token);
            await using var workbench = new WorkbenchSession(Guid.NewGuid());
            await using var connection = await Connection.ConnectAsync(workbench, token);
            var rootId = await OpenProjectAsync(connection, project);
            var selectedDocument = workbench.Layout.SelectedDocumentId;
            var arguments = await BuildArgumentsAsync(connection, rootId);
            var result = await connection.CallAsync("project_build", arguments);

            Assert.Equal("project_build_failed", result.GetProperty("code").GetString(), StringComparer.Ordinal);
            var data = result.GetProperty("data");
            Assert.Equal(7, data.GetProperty("exitCode").GetInt32());
            var diagnostic = Assert.Single(data.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal("src/main.asm", diagnostic.GetProperty("relativePath").GetString(), StringComparer.Ordinal);
            Assert.Equal("error", diagnostic.GetProperty("severity").GetString(), StringComparer.Ordinal);
            Assert.Equal("B100", diagnostic.GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.Equal("Unknown opcode", diagnostic.GetProperty("message").GetString(), StringComparer.Ordinal);
            Assert.Equal(4, diagnostic.GetProperty("position").GetProperty("line").GetInt32());
            Assert.Equal(7, diagnostic.GetProperty("position").GetProperty("column").GetInt32());
            Assert.Equal(selectedDocument, workbench.Layout.SelectedDocumentId);
        }
        finally { project.Delete(recursive: true); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-session-controls. Stale and read-only requests never start the configured process.</summary>
    [AvaloniaFact]
    public async Task Stale_and_read_only_build_requests_do_not_start_the_process()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var project = Directory.CreateTempSubdirectory("retro-ide-build-scope-");
        try
        {
            await WriteBuildAsync(project, "[IO.File]::WriteAllText('started', 'unexpected')", token);
            await using var workbench = new WorkbenchSession(Guid.NewGuid());
            await using var owner = await Connection.ConnectAsync(workbench, token);
            await using var observer = await Connection.ConnectAsync(workbench, token, canMutate: false);
            var rootId = await OpenProjectAsync(owner, project);
            var staleArguments = await BuildArgumentsAsync(owner, rootId);
            await owner.ChangeAsync("workbench_focus_tool", new(StringComparer.Ordinal) { ["toolId"] = "registers" });

            var stale = await owner.CallAsync("project_build", staleArguments);
            Assert.Equal("stale_revision", stale.GetProperty("code").GetString(), StringComparer.Ordinal);
            var observerArguments = await BuildArgumentsAsync(observer, rootId);
            var forbidden = await observer.CallAsync("project_build", observerArguments);
            Assert.Equal("forbidden", forbidden.GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.False(File.Exists(Path.Combine(project.FullName, "started")));
        }
        finally { project.Delete(recursive: true); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-session-controls. Cancelling the shared handle stops the build process.</summary>
    [AvaloniaFact]
    public async Task Background_build_cancelled_through_stdio_never_finishes_the_process()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var project = Directory.CreateTempSubdirectory("retro-ide-build-cancel-");
        try
        {
            await WriteBuildAsync(project, "[IO.File]::WriteAllText('started', 'started'); Start-Sleep -Seconds 20; "
                + "[IO.File]::WriteAllText('finished', 'unexpected')", token);
            await using var workbench = new WorkbenchSession(Guid.NewGuid());
            await using var http = await Connection.ConnectAsync(workbench, token);
            await using var stdio = await http.ConnectStdioAsync(Path.Combine(project.FullName, "attach.json"), shareGrant: true);
            var rootId = await OpenProjectAsync(http, project);
            var started = await http.ChangeAsync("project_build", new(StringComparer.Ordinal) { ["rootId"] = rootId, ["background"] = true });
            var operationId = started.GetProperty("data").GetProperty("operationId").GetGuid();
            var handle = new Dictionary<string, object?>(StringComparer.Ordinal) { ["operationId"] = operationId };
            while (!File.Exists(Path.Combine(project.FullName, "started")))
                await Task.Delay(25, token);
            var status = await http.CallAsync("workbench_operation_status", handle, stdio);
            Assert.Equal("running", status.GetProperty("data").GetProperty("state").GetString(), StringComparer.Ordinal);
            await http.ChangeAsync("workbench_operation_cancel", new(handle, StringComparer.Ordinal), stdio);
            var result = await WaitForOperationAsync(http, handle, token);
            Assert.Equal("cancelled", result.GetProperty("data").GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.False(File.Exists(Path.Combine(project.FullName, "finished")));
        }
        finally { project.Delete(recursive: true); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-build-launch; TEST-RETRO-007#ac-test-command-parity. Both Project surfaces dispatch once and publish the same diagnostic.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Build_surfaces_dispatch_a_registered_command_and_expose_the_failure_in_problems(bool useMenu)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var project = Directory.CreateTempSubdirectory("retro-ide-build-toolbar-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "main.asm"), "bad opcode", token);
            await WriteBuildAsync(project, "[IO.File]::WriteAllText('build-started', 'ready'); "
                + "for ($i = 0; $i -lt 160 -and !(Test-Path 'resume-build'); $i++) { Start-Sleep -Milliseconds 50 }; "
                + "[Console]::Error.WriteLine('main.asm(1,1): error B101: Bad instruction'); exit 7", token);
            await using var workbench = new WorkbenchSession(Guid.NewGuid());
            await using var http = await Connection.ConnectAsync(workbench, token);
            var window = new WorkbenchWindow(workbench);
            window.Show();
            try
            {
                await OpenProjectAsync(http, project);
                while (!workbench.View.BuildProjectCommand.CanExecute(null))
                    await Task.Delay(25, token);
                var activeDocument = workbench.Layout.SelectedDocumentId;
                var requested = new TaskCompletionSource<ViewCommandRequested>(TaskCreationOptions.RunContinuationsAsynchronously);
                var dispatches = 0;
                workbench.View.CommandRequested += (_, request) =>
                {
                    if (string.Equals(request.CommandId, "project.build", StringComparison.Ordinal))
                    {
                        dispatches++;
                        requested.TrySetResult(request);
                    }
                };

                var surface = FindProjectCommands(window);
                if (useMenu)
                    OpenBuildMenu(window, surface.Build);
                var invocation = WorkbenchRemoteControl.ClickAsync(window, useMenu ? "project.build.menu" : "project.build.toolbar");
                var command = await requested.Task.WaitAsync(token);
                while (!File.Exists(Path.Combine(project.FullName, "build-started")))
                    await Task.Delay(25, token);
                var overlay = ReadBuildWaitSurface(window, workbench);
                Assert.False(surface.BuildButton.IsEffectivelyEnabled);
                if (!useMenu)
                    OpenBuildMenu(window, surface.Build);
                Assert.False(surface.Build.IsEffectivelyEnabled);

                await File.WriteAllTextAsync(Path.Combine(project.FullName, "resume-build"), "continue", token);
                await invocation.WaitAsync(token);
                await Assert.IsAssignableFrom<Task>(command.Completion).WaitAsync(token);
                Assert.False(overlay.IsVisible);
                Assert.NotEqual("Wait", overlay.Cursor?.ToString(), StringComparer.Ordinal);
                Assert.Equal("project_build_failed", command.Result?.Code, StringComparer.Ordinal);
                Assert.Equal(1, dispatches);
                Assert.False(File.Exists(Path.Combine(project.FullName, "adapter-started")));
                Assert.Equal(command.RequestId, workbench.View.LastResult?.OperationId);
                Assert.Equal(activeDocument, workbench.Layout.SelectedDocumentId);
                var problem = Assert.Single(workbench.ProblemsView.Items);
                Assert.Contains("Bad instruction", problem.Title, StringComparison.Ordinal);
                Assert.Contains("main.asm", problem.Detail, StringComparison.Ordinal);
                Assert.Contains("B101", problem.Detail, StringComparison.Ordinal);
                workbench.ProblemsView.SelectedProblem = problem;
                await workbench.ProblemsView.OpenProblemCommand.ExecuteAsync(null);
                Assert.Equal("main.asm", workbench.Layout.CurrentSource?.RelativePath, StringComparer.Ordinal);
            }
            finally { window.Close(); }
        }
        finally { project.Delete(recursive: true); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-profile-contract. Start Debugging validates the captured project preset before running its build.</summary>
    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData("{\"version\":2,\"id\":\"unknown\"}")]
    public async Task Start_debugging_rejects_an_unconfigured_or_incompatible_target(string? preset)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-debug-config-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            await WriteBuildAsync(project, "[IO.File]::WriteAllText('started', 'unexpected')", token);
            if (preset is not null)
                await File.WriteAllTextAsync(Path.Combine(project.FullName, ".retroide", "launch.json"), preset, token);
            var state = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
            await using var workbench = new WorkbenchSession(state, savedLayout: null, localization: null, logs: null,
                emulatorDataFolder: scratch.CreateSubdirectory("data").FullName);
            await using var http = await Connection.ConnectAsync(workbench, token);
            var rootId = await OpenProjectAsync(http, project);
            var originalDocument = workbench.Layout.SelectedDocumentId;
            var request = await BuildArgumentsAsync(http, rootId);
            var outcome = await http.CallAsync("project_start_debugging", request);

            Assert.Equal("project_launch_configuration", outcome.GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.Equal(originalDocument, workbench.Layout.SelectedDocumentId);
            Assert.False(File.Exists(Path.Combine(project.FullName, "started")));
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static Border ReadBuildWaitSurface(WorkbenchWindow window, WorkbenchSession workbench)
    {
        var control = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
            string.Equals(AutomationProperties.GetAutomationId(button), "project.build.toolbar", StringComparison.Ordinal));
        var area = Assert.IsType<Grid>(control.GetVisualParent());
        var overlay = Assert.Single(area.Children.OfType<Border>());
        Assert.True(overlay.IsVisible);
        Assert.Equal("Wait", overlay.Cursor?.ToString(), StringComparer.Ordinal);
        Assert.False(control.IsEffectivelyEnabled);
        Assert.True(workbench.View.FocusCommand.CanExecute(null));
        return overlay;
    }

    private static async Task<JsonElement> WaitForOperationAsync(Connection connection, Dictionary<string, object?> handle, CancellationToken token)
    {
        while (true)
        {
            var result = await connection.CallAsync("workbench_operation_result", handle).ConfigureAwait(false);
            if (!string.Equals(result.GetProperty("code").GetString(), "operation_pending", StringComparison.Ordinal))
                return result;
            await Task.Delay(25, token).ConfigureAwait(false);
        }
    }

    private static async Task<Guid> OpenProjectAsync(Connection connection, DirectoryInfo project)
    {
        var opened = await connection.ChangeAsync("workspace_open_root", new(StringComparer.Ordinal)
        {
            ["path"] = project.FullName.Replace('\\', '/'),
            ["kind"] = "project",
        }).ConfigureAwait(false);
        return opened.GetProperty("data").GetProperty("id").GetGuid();
    }

    private static async Task<Dictionary<string, object?>> BuildArgumentsAsync(Connection connection, Guid rootId)
    {
        var view = await connection.CallAsync("workbench_get_context").ConfigureAwait(false);
        return new(StringComparer.Ordinal) { ["context"] = view.GetProperty("context"), ["rootId"] = rootId };
    }

    private static async Task WriteBuildAsync(DirectoryInfo project, string script, CancellationToken token)
    {
        var settings = project.CreateSubdirectory(".retroide");
        await File.WriteAllTextAsync(Path.Combine(project.FullName, "build.ps1"), script, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(settings.FullName, "build.json"), JsonSerializer.Serialize(new
        {
            version = 1,
            executable = "pwsh",
            arguments = new[] { "-NoProfile", "-NonInteractive", "-File", "./build.ps1" },
        }), token).ConfigureAwait(false);
    }
}
