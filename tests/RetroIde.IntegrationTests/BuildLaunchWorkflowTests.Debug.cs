using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Testing;
using RetroIde.Workbench;
using Xunit;
using Connection = RetroIde.IntegrationTests.GitWorkspaceStateTests.WorkspaceConnection;
using Pin = RetroIde.Application.Emulators.EmulatorBundleStore.Pin;

namespace RetroIde.IntegrationTests;

public sealed partial class BuildLaunchWorkflowTests
{
    /// <summary>TEST-RETRO-002#verify-ac-build-launch; TEST-RETRO-010#ac-test-session-contract.</summary>
    [AvaloniaTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Debug_launch_opens_the_installed_binding_only_after_a_successful_build(bool buildSucceeds, bool desktop)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-debug-binding-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            var (store, pin) = await InstallLaunchFixtureAsync(data.FullName, token);
            await WriteLaunchProjectAsync(project, buildSucceeds
                ? "[IO.File]::WriteAllText('build-complete', 'built')"
                : "[Console]::Error.WriteLine('main.asm(1,1): error B102: Bad target build'); exit 7", token);
            var state = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
            await using (var workbench = new WorkbenchSession(state, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName))
            {
                await using var http = await Connection.ConnectAsync(workbench, token);
                var projectId = await OpenProjectAsync(http, project);
                await SelectFixturePinAsync(http, projectId, pin);
                await using var stdio = await http.ConnectStdioAsync(Path.Combine(scratch.FullName, "attach.json"), shareGrant: true);
                var startingDocument = workbench.Layout.SelectedDocumentId;
                var args = await BuildArgumentsAsync(http, projectId);
                var result = desktop ? await InvokeDesktopDebuggingAsync(workbench, token)
                    : await http.CallAsync("project_start_debugging", args, buildSucceeds ? stdio : null);
                if (buildSucceeds)
                    await AssertStartedAsync(result, workbench, project, pin, token);
                else
                    AssertFailedBuild(result, workbench, project, startingDocument);
            }

            Assert.Equal(buildSucceeds, File.Exists(Path.Combine(project.FullName, "adapter-closed")));
            Assert.Equal(EmulatorBundleStore.Removal.Removed, store.Remove(pin, RuntimeInformation.RuntimeIdentifier, token));
        }
        finally { scratch.Delete(recursive: true); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-session-controls. A changed pin rejects launch after the captured build.</summary>
    [AvaloniaFact]
    public async Task Changing_the_selected_pin_during_build_blocks_the_launch()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-debug-retarget-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            var (_, first) = await InstallLaunchFixtureAsync(data.FullName, token);
            var (_, second) = await InstallLaunchFixtureAsync(data.FullName, token, version: "1.1.0", revision: 'b');
            await WriteLaunchProjectAsync(project, "[IO.File]::WriteAllText('build-started', 'ready'); "
                + "for ($i = 0; $i -lt 180 -and !(Test-Path 'resume-build'); $i++) { Start-Sleep -Milliseconds 50 }; "
                + "if (!(Test-Path 'resume-build')) { exit 9 }; [IO.File]::WriteAllText('build-complete', 'built')", token);

            var state = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
            await using var workbench = new WorkbenchSession(state, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
            await using var http = await Connection.ConnectAsync(workbench, token);
            var rootId = await OpenProjectAsync(http, project);
            await SelectFixturePinAsync(http, rootId, first);
            var started = await http.ChangeAsync("project_start_debugging", new(StringComparer.Ordinal) { ["rootId"] = rootId, ["background"] = true });
            var operationId = started.GetProperty("data").GetProperty("operationId").GetGuid();
            while (!File.Exists(Path.Combine(project.FullName, "build-started")))
                await Task.Delay(25, token);

            await SelectFixturePinAsync(http, rootId, second);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "resume-build"), "continue", token);
            var completed = await WaitForOperationAsync(http, new(StringComparer.Ordinal) { ["operationId"] = operationId }, token);
            var result = completed.GetProperty("data");
            Assert.Equal("revision_conflict", result.GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.True(File.Exists(Path.Combine(project.FullName, "build-complete")));
            Assert.False(File.Exists(Path.Combine(project.FullName, "adapter-started")));
        }
        finally { scratch.Delete(recursive: true); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-session-controls. A pending open cannot publish after its bundle or preset changes.</summary>
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Changing_the_target_during_adapter_open_releases_the_stale_session(bool changePreset, bool detachOnly)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-debug-opening-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            var (_, first) = await InstallLaunchFixtureAsync(data.FullName, token);
            var (_, second) = await InstallLaunchFixtureAsync(data.FullName, token, version: "1.1.0", revision: 'b');
            await WriteLaunchProjectAsync(project, "[IO.File]::WriteAllText('build-complete', 'built')", token);
            if (detachOnly)
                await ChangeLaunchFieldAsync(project, "connection", "mode", "adapter-owned", token);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "hold-adapter"), "hold", token);

            var state = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
            await using var workbench = new WorkbenchSession(state, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
            await using var http = await Connection.ConnectAsync(workbench, token);
            var rootId = await OpenProjectAsync(http, project);
            await SelectFixturePinAsync(http, rootId, first);
            var original = workbench.Layout.SelectedDocumentId;
            var started = await http.ChangeAsync("project_start_debugging", new(StringComparer.Ordinal)
                { ["rootId"] = rootId, ["background"] = true });
            var operationId = started.GetProperty("data").GetProperty("operationId").GetGuid();
            while (!File.Exists(Path.Combine(project.FullName, "adapter-started")))
                await Task.Delay(25, token);

            if (changePreset)
            {
                await ChangeLaunchFieldAsync(project, "machine", "id", "different-machine", token);
            }
            else
                await SelectFixturePinAsync(http, rootId, second);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "resume-adapter"), "continue", token);
            var completed = await WaitForOperationAsync(http, new(StringComparer.Ordinal) { ["operationId"] = operationId }, token);
            var result = completed.GetProperty("data");
            Assert.Equal(detachOnly ? AdapterErrorCodes.UnknownOutcome : AdapterErrorCodes.RevisionConflict,
                result.GetProperty("code").GetString(), StringComparer.Ordinal);
            if (detachOnly)
                Assert.NotEqual(Guid.Empty, result.GetProperty("data").GetProperty("outstandingLaunch").GetProperty("instanceId").GetGuid());
            Assert.Equal(original, workbench.Layout.SelectedDocumentId, StringComparer.Ordinal);
            Assert.True(File.Exists(Path.Combine(project.FullName, "adapter-closed")));
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task ChangeLaunchFieldAsync(DirectoryInfo project, string section, string name, string value, CancellationToken token)
    {
        var path = Path.Combine(project.FullName, ".retroide", "launch.json");
        var document = JsonNode.Parse(await File.ReadAllTextAsync(path, token).ConfigureAwait(false))!.AsObject();
        document[section]![name] = value;
        await File.WriteAllTextAsync(path, document.ToJsonString(), token).ConfigureAwait(false);
    }

    /// <summary>TEST-RETRO-002#verify-ac-session-controls. A cancelled debug build must never open the binding.</summary>
    [AvaloniaFact]
    public async Task Cancelling_debug_build_through_stdio_leaves_the_emulator_closed()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-debug-cancel-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            var (_, pin) = await InstallLaunchFixtureAsync(data.FullName, token);
            await WriteLaunchProjectAsync(project, "[IO.File]::WriteAllText('build-started', 'ready'); Start-Sleep -Seconds 20; "
                + "[IO.File]::WriteAllText('build-complete', 'unexpected')", token);
            var state = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
            await using var workbench = new WorkbenchSession(state, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
            await using var http = await Connection.ConnectAsync(workbench, token);
            await using var stdio = await http.ConnectStdioAsync(Path.Combine(scratch.FullName, "attach.json"), shareGrant: true);
            var rootId = await OpenProjectAsync(http, project);
            await SelectFixturePinAsync(http, rootId, pin);
            var original = workbench.Layout.SelectedDocumentId;
            var started = await http.ChangeAsync("project_start_debugging", new(StringComparer.Ordinal)
                { ["rootId"] = rootId, ["background"] = true });
            var handle = new Dictionary<string, object?>(StringComparer.Ordinal)
                { ["operationId"] = started.GetProperty("data").GetProperty("operationId").GetGuid() };
            while (!File.Exists(Path.Combine(project.FullName, "build-started")))
                await Task.Delay(25, token);

            await http.ChangeAsync("workbench_operation_cancel", new(handle, StringComparer.Ordinal), stdio);
            var completed = await WaitForOperationAsync(http, handle, token);
            Assert.Equal("cancelled", completed.GetProperty("data").GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.Equal(original, workbench.Layout.SelectedDocumentId, StringComparer.Ordinal);
            Assert.False(File.Exists(Path.Combine(project.FullName, "build-complete")));
            Assert.False(File.Exists(Path.Combine(project.FullName, "adapter-started")));
        }
        finally { scratch.Delete(recursive: true); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-session-controls. Both transports reject reattaching through a new-launch preset.</summary>
    [AvaloniaFact]
    public async Task Reattach_refuses_a_launch_preset_while_leaving_the_project_unbuilt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var project = Directory.CreateTempSubdirectory("retro-ide-reattach-scope-");
        try
        {
            await WriteLaunchProjectAsync(project, "[IO.File]::WriteAllText('build-complete', 'unexpected build')", token);
            await using var workbench = new WorkbenchSession(Guid.NewGuid());
            await using var http = await Connection.ConnectAsync(workbench, token);
            var rootId = await OpenProjectAsync(http, project);
            await using var stdio = await http.ConnectStdioAsync(Path.Combine(project.FullName, "attach.json"), shareGrant: true);
            var args = await BuildArgumentsAsync(http, rootId);
            var overHttp = await http.CallAsync("project_reattach_emulator", args);
            var overStdio = await http.CallAsync("project_reattach_emulator", args, stdio);
            Assert.Equal("project_reattach_configuration", overHttp.GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.Equal("project_reattach_configuration", overStdio.GetProperty("code").GetString(), StringComparer.Ordinal);
            Assert.False(File.Exists(Path.Combine(project.FullName, "build-complete")));
        }
        finally { project.Delete(recursive: true); }
    }

    private static async Task<JsonElement> InvokeDesktopDebuggingAsync(WorkbenchSession workbench, CancellationToken token)
    {
        var window = new WorkbenchWindow(workbench);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            while (!workbench.View.StartDebuggingCommand.CanExecute(null))
                await Task.Delay(25, token).ConfigureAwait(true);
            await WorkbenchRemoteControl.ClickAsync(window, "project.debug.start.toolbar").ConfigureAwait(true);
            await Assert.IsAssignableFrom<Task>(workbench.View.StartDebuggingCommand.ExecutionTask).WaitAsync(token).ConfigureAwait(true);
            return JsonSerializer.SerializeToElement(workbench.View.LastResult, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(token).ConfigureAwait(true);
        }
    }

    private static async Task AssertStartedAsync(JsonElement outcome, WorkbenchSession workbench, DirectoryInfo project, Pin pin,
        CancellationToken token)
    {
        Assert.Equal("ok", outcome.GetProperty("code").GetString(), StringComparer.Ordinal);
        Assert.Equal("emulation", workbench.Layout.SelectedDocumentId, StringComparer.Ordinal);
        var data = outcome.GetProperty("data");
        var identity = data.GetProperty("session").GetProperty("identity");
        Assert.Equal(LaunchAdapterFixture.AdapterId, identity.GetProperty("adapterId").GetString(), StringComparer.Ordinal);
        Assert.Equal(pin.Version, identity.GetProperty("bundleVersion").GetString(), StringComparer.Ordinal);
        Assert.NotEqual(Guid.Empty, identity.GetProperty("instanceId").GetGuid());
        Assert.Equal("fixture-debug", await File.ReadAllTextAsync(Path.Combine(project.FullName, "adapter-started"), token).ConfigureAwait(false));
    }

    private static void AssertFailedBuild(JsonElement outcome, WorkbenchSession workbench, DirectoryInfo project, string? originalDocument)
    {
        Assert.Equal("project_build_failed", outcome.GetProperty("code").GetString(), StringComparer.Ordinal);
        Assert.Equal(originalDocument, workbench.Layout.SelectedDocumentId, StringComparer.Ordinal);
        Assert.False(File.Exists(Path.Combine(project.FullName, "adapter-started")));
        var diagnostics = outcome.GetProperty("data").GetProperty("build").GetProperty("diagnostics").EnumerateArray();
        Assert.Equal("B102", Assert.Single(diagnostics).GetProperty("code").GetString(), StringComparer.Ordinal);
        Assert.Contains("Bad target build", Assert.Single(workbench.ProblemsView.Items).Title, StringComparison.Ordinal);
    }

    private static async Task WriteLaunchProjectAsync(DirectoryInfo project, string build, CancellationToken token)
    {
        await WriteBuildAsync(project, build, token).ConfigureAwait(false);
        var preset = new
        {
            version = 1,
            id = "fixture-debug",
            label = "Debug Fixture",
            machine = new { id = "fixture-machine" },
            connection = new
            {
                adapter = LaunchAdapterFixture.AdapterId,
                bundle = new { bucket = "test", id = "debug-fixture" },
                mode = "launch",
                settings = new { projectRoot = project.FullName.Replace('\\', '/') },
            },
        };
        await File.WriteAllTextAsync(Path.Combine(project.FullName, ".retroide", "launch.json"), JsonSerializer.Serialize(preset), token)
            .ConfigureAwait(false);
    }

    private static async Task SelectFixturePinAsync(Connection connection, Guid project, Pin pin)
    {
        await connection.ChangeAsync("emulator_select_bundle", new(StringComparer.Ordinal)
        {
            ["rootId"] = project,
            ["pin"] = new { bucket = pin.Bucket, bundle = pin.Bundle, version = pin.Version, manifestRevision = pin.ManifestRevision },
        }).ConfigureAwait(false);
    }

    private static async Task<(EmulatorBundleStore Store, Pin Pin)> InstallLaunchFixtureAsync(string data,
        CancellationToken token, string version = "1.0.0", char revision = 'a')
    {
        const string binding = "adapter/Fixture.dll";
        var executable = OperatingSystem.IsWindows() ? "bin/fixture.exe" : "bin/fixture";
        var runtime = RuntimeInformation.RuntimeIdentifier;
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntryFromFile(typeof(LaunchAdapterFixture).Assembly.Location, binding, CompressionLevel.Fastest);
            var executableEntry = zip.CreateEntry(executable);
            executableEntry.ExternalAttributes = 0x81ed << 16;
            using var output = new StreamWriter(executableEntry.Open());
            output.Write("Launch fixture executable placeholder.");
        }

        var digest = Convert.ToHexString(SHA256.HashData(archive.ToArray())).ToLowerInvariant();
        var pin = new Pin("test", "debug-fixture", version, new string(revision, 40));
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            id = pin.Bundle,
            version = pin.Version,
            name = "Debug fixture",
            description = "Installed binding exercise.",
            homepage = "https://example.invalid/debug-fixture",
            license = "MIT",
            adapterId = LaunchAdapterFixture.AdapterId,
            adapterApi = new[] { "1.0" },
            targets = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [runtime] = new
                {
                    url = "https://example.invalid/debug-fixture.zip",
                    sha256 = digest,
                    entryPoints = new { binding, emulator = executable },
                },
            },
        });

        var store = new EmulatorBundleStore(Path.Combine(data, "emulators"));
        archive.Position = 0;
        await store.InstallAsync(pin, runtime, AdapterContract.CurrentVersion, manifest, archive, token).ConfigureAwait(false);
        return (store, pin);
    }
}
