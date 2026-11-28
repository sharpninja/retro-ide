using System.Text.Json;
using Avalonia.Headless.XUnit;
using RetroIde.Application.Workspaces;
using RetroIde.Workbench;
using Xunit;
using Connection = RetroIde.IntegrationTests.GitWorkspaceStateTests.WorkspaceConnection;
using Pin = RetroIde.Application.Emulators.EmulatorBundleStore.Pin;

namespace RetroIde.IntegrationTests;

public sealed partial class BuildLaunchWorkflowTests
{
    private const string LaunchRecoveryTool = "project_list_unconfirmed_emulator_launches";

    /// <summary>TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-015#ac-test-mcp-scope.</summary>
    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task An_authorized_project_can_read_the_unconfirmed_worker_after_origin_retirement(int storageFailures)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-rejected-debug-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            var (_, pin) = await InstallLaunchFixtureAsync(data.FullName, token).ConfigureAwait(true);
            await WriteLaunchProjectAsync(project, "[IO.File]::WriteAllText('build-complete', 'built')", token).ConfigureAwait(true);
            if (OperatingSystem.IsLinux())
                await File.WriteAllTextAsync(Path.Combine(project.FullName, ".retroide", "build.json"),
                    """{"version":1,"executable":"bash","arguments":["-c","printf built > build-complete"]}""", token).ConfigureAwait(true);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "hold-initial-state"), "hold", token).ConfigureAwait(true);
            var (operation, instance) = await RetireOpeningProjectAsync(scratch, project, data, pin, storageFailures, token).ConfigureAwait(true);
            await VerifyReopenedRecoveryAsync(scratch, project, data, operation, instance, storageFailures, token).ConfigureAwait(true);
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task<(Guid Operation, Guid Instance)> RetireOpeningProjectAsync(DirectoryInfo scratch,
        DirectoryInfo project, DirectoryInfo data, Pin pin, int storageFailures, CancellationToken token)
    {
        var state = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "origin.json"));
        await using var workbench = new WorkbenchSession(state, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
        await using var origin = await Connection.ConnectAsync(workbench, token).ConfigureAwait(true);
        var rootId = await OpenProjectAsync(origin, project).ConfigureAwait(true);
        await SelectFixturePinAsync(origin, rootId, pin).ConfigureAwait(true);
        var opening = await origin.ChangeAsync("project_start_debugging", new(StringComparer.Ordinal)
            { ["rootId"] = rootId, ["background"] = true }).ConfigureAwait(true);
        var operation = opening.GetProperty("data").GetProperty("operationId").GetGuid();
        var entered = Path.Combine(project.FullName, "adapter-initial-state");
        var handle = new Dictionary<string, object?>(StringComparer.Ordinal) { ["operationId"] = operation };
        while (!File.Exists(entered))
        {
            var status = await origin.CallAsync("workbench_operation_result", handle).ConfigureAwait(true);
            Assert.True(File.Exists(entered) || status.GetProperty("code").GetString() == "operation_pending", status.ToString());
            await Task.Delay(50, token).ConfigureAwait(true);
        }
        var instance = Guid.Parse(await File.ReadAllTextAsync(entered, token).ConfigureAwait(true));
        if (storageFailures > 0)
            await File.WriteAllTextAsync(Path.Combine(data.FullName, "emulators", "unconfirmed-launches"), "unavailable", token).ConfigureAwait(true);
        if (storageFailures > 1)
            await File.WriteAllTextAsync(Path.Combine(data.FullName, "emulators", "unconfirmed-launches-recovery"), "unavailable", token).ConfigureAwait(true);
        workbench.Controller.Unregister(workbench.View);
        AssertRejected(await origin.CallAsync(LaunchRecoveryTool, RootArgument(rootId)).ConfigureAwait(true), "view_closed");
        return (operation, instance);
    }

    private static async Task VerifyReopenedRecoveryAsync(DirectoryInfo scratch, DirectoryInfo project, DirectoryInfo data,
        Guid operation, Guid instance, int storageFailures, CancellationToken token)
    {
        var state = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "reopened.json"));
        await using var workbench = new WorkbenchSession(state, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
        await using var owner = await Connection.ConnectAsync(workbench, token).ConfigureAwait(true);
        var projectId = await OpenProjectAsync(owner, project).ConfigureAwait(true);
        var siblingId = await OpenProjectAsync(owner, scratch.CreateSubdirectory("sibling")).ConfigureAwait(true);
        await using var stdio = await owner.ConnectStdioAsync(Path.Combine(scratch.FullName, "reopened-attach.json"), shareGrant: true).ConfigureAwait(true);
        JsonElement result;
        while (true)
        {
            var reply = await owner.CallAsync(LaunchRecoveryTool, RootArgument(projectId)).ConfigureAwait(true);
            Assert.Equal("ok", reply.GetProperty("code").GetString(), StringComparer.Ordinal);
            result = reply.GetProperty("data");
            if (result.EnumerateArray().Any(entry => entry.TryGetProperty("session", out var session) && session.ValueKind == JsonValueKind.Object))
                break;
            await Task.Delay(25, token).ConfigureAwait(true);
        }
        var recorded = Assert.Single(result.EnumerateArray());
        if (storageFailures == 2)
        {
            var guard = Path.Combine(data.FullName, "emulators", "unconfirmed-launches-journal");
            Assert.True(Directory.Exists(guard), "The retry guard existed only in the retiring process.");
            using var persisted = JsonDocument.Parse(await File.ReadAllTextAsync(
                Assert.Single(Directory.EnumerateFiles(guard, $"{operation:N}.json", SearchOption.AllDirectories)), token).ConfigureAwait(true));
            Assert.Equal(instance, persisted.RootElement.GetProperty("session").GetProperty("instanceId").GetGuid());
        }
        Assert.Equal(operation, recorded.GetProperty("operationId").GetGuid());
        Assert.Equal(instance, recorded.GetProperty("session").GetProperty("instanceId").GetGuid());
        var bridge = await owner.CallAsync(LaunchRecoveryTool, RootArgument(projectId), stdio).ConfigureAwait(true);
        Assert.True(JsonElement.DeepEquals(result, bridge.GetProperty("data")));
        var sibling = await owner.CallAsync(LaunchRecoveryTool, RootArgument(siblingId), stdio).ConfigureAwait(true);
        Assert.Empty(sibling.GetProperty("data").EnumerateArray());
        AssertRejected(await owner.CallAsync(LaunchRecoveryTool, RootArgument(Guid.NewGuid())).ConfigureAwait(true), "project_not_open");
        Assert.False(File.Exists(Path.Combine(project.FullName, "adapter-closed")));

        File.Delete(Path.Combine(project.FullName, "hold-initial-state"));
        File.Delete(Path.Combine(project.FullName, "build-complete"));
        var context = await owner.CallAsync("workbench_get_context").ConfigureAwait(true);
        var retryArgs = RootArgument(projectId);
        retryArgs["context"] = context.GetProperty("context");
        var retry = await owner.CallAsync("project_start_debugging", retryArgs).ConfigureAwait(true);
        Assert.Equal("unknown_outcome", retry.GetProperty("code").GetString(), StringComparer.Ordinal);
        Assert.Equal(instance, retry.GetProperty("data").GetProperty("outstandingLaunch").GetProperty("instanceId").GetGuid());
        Assert.False(File.Exists(Path.Combine(project.FullName, "build-complete")));

        await File.WriteAllTextAsync(Path.Combine(project.FullName, "confirmed-worker-stop"), instance.ToString("D"), token).ConfigureAwait(true);
        var rerun = await owner.ChangeAsync("project_start_debugging", RootArgument(projectId), stdio).ConfigureAwait(true);
        Assert.NotEqual(instance, rerun.GetProperty("data").GetProperty("session").GetProperty("identity").GetProperty("instanceId").GetGuid());
        Assert.Empty((await owner.CallAsync(LaunchRecoveryTool, RootArgument(projectId)).ConfigureAwait(true)).GetProperty("data").EnumerateArray());
    }

    private static Dictionary<string, object?> RootArgument(Guid rootId) => new(StringComparer.Ordinal) { ["rootId"] = rootId };
}
