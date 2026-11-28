using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using ModelContextProtocol;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Workbench;
using Xunit;
using Connection = RetroIde.IntegrationTests.GitWorkspaceStateTests.WorkspaceConnection;

namespace RetroIde.IntegrationTests;

public sealed partial class BuildLaunchWorkflowTests
{
    /// <summary>TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-015#ac-test-mcp-scope. Observe adapter events and keep session lists within a live grant.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Emulator_lifecycle_and_event_feed_status_reach_the_tab_and_both_transports(bool fault)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var scratch = Directory.CreateTempSubdirectory("retro-ide-debug-lifecycle-");
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("data");
            var (_, pin) = await InstallLaunchFixtureAsync(data.FullName, token).ConfigureAwait(true);
            await WriteLaunchProjectAsync(project, "[IO.File]::WriteAllText('build-complete', 'built')", token).ConfigureAwait(true);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "watch-adapter"), fault ? "fault" : "subscribe", token).ConfigureAwait(true);
            var workspace = new WorkspaceExplorerStore(Path.Combine(scratch.FullName, "workspace.json"));
            await using var workbench = new WorkbenchSession(workspace, savedLayout: null, localization: null, logs: null, emulatorDataFolder: data.FullName);
            await using var http = await Connection.ConnectAsync(workbench, token).ConfigureAwait(true);
            var projectId = await OpenProjectAsync(http, project).ConfigureAwait(true);
            await SelectFixturePinAsync(http, projectId, pin).ConfigureAwait(true);
            await using var stdio = await http.ConnectStdioAsync(Path.Combine(scratch.FullName, "attach.json"), shareGrant: true).ConfigureAwait(true);

            var window = new WorkbenchWindow(workbench);
            window.Show();
            try
            {
                var arguments = await BuildArgumentsAsync(http, projectId).ConfigureAwait(true);
                var launched = await http.CallAsync("project_start_debugging", arguments).ConfigureAwait(true);
                Assert.Equal("ok", launched.GetProperty("code").GetString(), StringComparer.Ordinal);
                var session = launched.GetProperty("data").GetProperty("session").GetProperty("identity").GetProperty("instanceId").GetGuid();
                Assert.Equal("emulation", workbench.Layout.SelectedDocumentId, StringComparer.Ordinal);
                await WaitForSessionTextAsync(window, $"{session:D} · Connected", token).ConfigureAwait(true);
                Dictionary<string, object?> input = new(StringComparer.Ordinal) { ["rootId"] = projectId };
                if (fault)
                {
                    await File.WriteAllTextAsync(Path.Combine(project.FullName, "adapter-events-unavailable"), "outage", token).ConfigureAwait(true);
                    await WaitForSessionTextAsync(window, $"{session:D} · Event feed unavailable", token).ConfigureAwait(true);
                    var degraded = await http.CallAsync("project_list_emulator_sessions", input, stdio).ConfigureAwait(true);
                    var sessionEntry = Assert.Single(degraded.GetProperty("data").EnumerateArray());
                    Assert.Equal(AdapterErrorCodes.EventStreamUnavailable, sessionEntry.GetProperty("observationErrorCode").GetString(), StringComparer.Ordinal);
                    Assert.Equal((int)SessionLifecycle.Connected, sessionEntry.GetProperty("state").GetProperty("lifecycle").GetInt32());
                    await File.WriteAllTextAsync(Path.Combine(project.FullName, "adapter-events-recovered"), "reconnected", token).ConfigureAwait(true);
                    await WaitForSessionTextAsync(window, $"{session:D} · Connected", token).ConfigureAwait(true);
                }
                await File.WriteAllTextAsync(Path.Combine(project.FullName, "adapter-control-lost"), "disconnected", token).ConfigureAwait(true);
                await WaitForSessionTextAsync(window, $"{session:D} · {(fault ? "Worker faulted" : "Disconnected")}", token).ConfigureAwait(true);

                var fromHttp = await http.CallAsync("project_list_emulator_sessions", input).ConfigureAwait(true);
                var fromStdio = await http.CallAsync("project_list_emulator_sessions", input, stdio).ConfigureAwait(true);
                var entry = Assert.Single(fromHttp.GetProperty("data").EnumerateArray());
                var state = entry.GetProperty("state");
                Assert.Equal(session, state.GetProperty("identity").GetProperty("instanceId").GetGuid());
                Assert.Equal((int)(fault ? SessionLifecycle.Faulted : SessionLifecycle.Disconnected), state.GetProperty("lifecycle").GetInt32());
                Assert.Equal(2UL, state.GetProperty("stateRevision").GetUInt64());
                Assert.Equal(fromHttp.GetProperty("data").GetRawText(), fromStdio.GetProperty("data").GetRawText(), StringComparer.Ordinal);
                Assert.False(File.Exists(Path.Combine(project.FullName, "adapter-closed")));
                if (!fault)
                    await VerifySessionListScopeAsync(workbench, http, input, scratch.FullName, token).ConfigureAwait(true);
            }
            finally { window.Close(); }
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task VerifySessionListScopeAsync(WorkbenchSession workbench, Connection owner,
        Dictionary<string, object?> request, string scratch, CancellationToken token)
    {
        const string tool = "project_list_emulator_sessions";
        await using var outsider = new WorkbenchSession(Guid.NewGuid());
        await using var foreign = await Connection.ConnectAsync(outsider, token).ConfigureAwait(true);
        await using var foreignStdio = await foreign.ConnectStdioAsync(Path.Combine(scratch, "foreign-attach.json"), shareGrant: true)
            .ConfigureAwait(true);
        AssertRejected(await foreign.CallAsync(tool, request).ConfigureAwait(true), "project_not_open");
        AssertRejected(await foreign.CallAsync(tool, request, foreignStdio).ConfigureAwait(true), "project_not_open");

        await using var observer = await Connection.ConnectAsync(workbench, token, canMutate: false).ConfigureAwait(true);
        await using var observerStdio = await observer.ConnectStdioAsync(Path.Combine(scratch, "observer-attach.json"), shareGrant: true)
            .ConfigureAwait(true);
        Assert.Single((await observer.CallAsync(tool, request).ConfigureAwait(true)).GetProperty("data").EnumerateArray());
        Assert.Single((await observer.CallAsync(tool, request, observerStdio).ConfigureAwait(true)).GetProperty("data").EnumerateArray());
        observer.Revoke();
        var denial = await Record.ExceptionAsync(() => observer.CallAsync(tool, request)).ConfigureAwait(true);
        Assert.True(denial is McpException or HttpRequestException, $"The revoked grant could still read the session list: {denial}");
        var deniedBridge = await observerStdio.CallToolAsync(tool, request, cancellationToken: token).ConfigureAwait(true);
        Assert.True(deniedBridge.IsError);
        Assert.Null(deniedBridge.StructuredContent);
        Assert.Single((await owner.CallAsync(tool, request).ConfigureAwait(true)).GetProperty("data").EnumerateArray());

        await using var ownerStdio = await owner.ConnectStdioAsync(Path.Combine(scratch, "closing-attach.json"), shareGrant: true)
            .ConfigureAwait(true);
        workbench.Controller.Unregister(workbench.View);
        AssertRejected(await owner.CallAsync(tool, request).ConfigureAwait(true), "view_closed");
        AssertRejected(await owner.CallAsync(tool, request, ownerStdio).ConfigureAwait(true), "view_closed");
    }

    private static void AssertRejected(JsonElement reply, string code)
    {
        Assert.Equal(code, reply.GetProperty("code").GetString(), StringComparer.Ordinal);
        Assert.False(reply.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null);
    }

    private static async Task WaitForSessionTextAsync(Window window, string expected, CancellationToken token)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(4);
        do
        {
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains(expected, StringComparison.Ordinal) == true))
                return;
            await Task.Delay(25, token).ConfigureAwait(true);
        } while (DateTimeOffset.UtcNow < until);
        Assert.Fail($"The Emulation tab did not display {expected}.");
    }
}
