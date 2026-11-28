using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using RetroIde.Application;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Mcp;
using RetroIde.Workbench;

namespace RetroIde.NativeTests;

internal static partial class ProductionAttachmentTests
{
    /// <summary>TEST-RETRO-001#verify-ac-behavior-desktop-2; TEST-RETRO-002#verify-ac-session-controls.</summary>
    internal static async Task RunLiveUaeRestartAsync()
    {
        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
            ?? throw new InvalidOperationException("The installed UAE restart fixture is required.");
        var scratch = Directory.CreateTempSubdirectory("retro-ide-uae-desktop-restart-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = timeout.Token;
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("desktop");
            var (preset, pin) = await LiveUaeWorkbenchTests.PrepareAsync(fixture, project, data, token).ConfigureAwait(false);
            var before = await LaunchAndCloseAsync(data.FullName, project.FullName, token).ConfigureAwait(false);
            VerifySavedFloat(data.FullName);

            var build = Path.Combine(project.FullName, "build-complete");
            Require(File.Exists(build), "The production start route did not build the UAE project.");
            File.Delete(build);
            await LiveUaeWorkbenchTests.PrepareAttachAsync(preset, project, before.Session.InstanceId, token).ConfigureAwait(false);
            await VerifyIndependentAccessAsync(data.FullName, project.FullName, pin, before, token).ConfigureAwait(false);

            var after = await ReopenAndAttachAsync(data.FullName, before, token).ConfigureAwait(false);
            Require(!File.Exists(build), "The restored desktop ran the build during reattachment.");
            VerifySavedFloat(data.FullName);
            Console.WriteLine($"Production desktop {before.Pid} closed with a floating Registers pane. Desktop {after} restored the native float and reattached to UAE instance {before.Session.InstanceId:D}.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task<ClosedDesktop> LaunchAndCloseAsync(string data, string project, CancellationToken token)
    {
        await using var desktop = new Desktop(data, remoteControl: true, captureCommands: true);
        var path = await desktop.WaitForAttachmentAsync(token).ConfigureAwait(false);
        var descriptor = AttachmentDescriptor.Read(path);
        using var http = descriptor.CreateHttpClient();
        await using var client = await ConnectAsync(descriptor, http, token).ConfigureAwait(false);
        var rootId = await OpenNativeProjectAsync(client, project, token).ConfigureAwait(false);
        await desktop.RunUiCommandAsync("start-debugging", token).ConfigureAwait(false);
        var session = await ReadSelectedSessionAsync(client, rootId, token).ConfigureAwait(false);

        await desktop.RunUiCommandAsync("float-registers", token).ConfigureAwait(false);
        var focused = await ReadContextAsync(client, token).ConfigureAwait(false);
        if (!string.Equals(focused.ActiveToolId, "registers", StringComparison.Ordinal))
            focused = await FocusAsync(client, focused, "registers", token).ConfigureAwait(false);
        await desktop.CloseAsync(input: null, token).ConfigureAwait(false);
        await desktop.WaitForExitAsync(token).ConfigureAwait(false);
        Require(!File.Exists(path), "The closed desktop retained its attachment descriptor.");
        await RequireUnavailableAsync(client, focused, "HTTP", token).ConfigureAwait(false);
        return new(desktop.Process.Id, focused, rootId, session);
    }

    private static async Task<Guid> OpenNativeProjectAsync(McpClient client, string project, CancellationToken token)
    {
        var initial = await ReadContextAsync(client, token).ConfigureAwait(false);
        var opened = await client.CallToolAsync("workspace_open_root", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["context"] = JsonSerializer.SerializeToElement(initial, WireJson.Options), ["path"] = project, ["kind"] = "project",
        }, cancellationToken: token).ConfigureAwait(false);
        Require(Code(opened) == "ok", $"Could not open the test project: {opened.StructuredContent}.");
        return opened.StructuredContent!.Value.GetProperty("data").GetProperty("id").GetGuid();
    }

    private static async Task VerifyIndependentAccessAsync(string data, string project, EmulatorBundleStore.Pin pin,
        ClosedDesktop before, CancellationToken token)
    {
        var root = new WorkspaceExplorer.Root(before.RootId, WorkspaceExplorer.RootKind.Project, project);
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(project, ".retroide", "launch.json"), token).ConfigureAwait(false));
        var attach = ProjectLaunchPreset.Parse(json.RootElement) ?? throw new InvalidOperationException("The UAE attach preset is invalid.");
        var workspace = new EmulatorWorkspace(Path.Combine(data, "emulators"), NullLogger.Instance);
        var result = await workspace.OpenCapturedAsync(root, pin, attach.Plan, token).ConfigureAwait(false);
        var independent = LiveProviderConformance.Required(result);
        await using var lifetime = independent.ConfigureAwait(false);
        var state = independent.InitialState;
        Require(state.Identity == before.Session && state.Execution == ExecutionStatus.Running &&
            state.ClosePolicy == SessionClosePolicy.Detach, "The original UAE guest was unavailable while the desktop was closed.");
        Console.WriteLine($"UAE instance {state.Identity.InstanceId:D} was accessible through its independently installed binding between desktop processes.");
    }

    private static async Task<int> ReopenAndAttachAsync(string data, ClosedDesktop before, CancellationToken token)
    {
        await using var desktop = new Desktop(data, remoteControl: true, captureCommands: true);
        var path = await desktop.WaitForAttachmentAsync(token).ConfigureAwait(false);
        var descriptor = AttachmentDescriptor.Read(path);
        using var http = descriptor.CreateHttpClient();
        await using var client = await ConnectAsync(descriptor, http, token).ConfigureAwait(false);
        var restored = await ReadContextAsync(client, token).ConfigureAwait(false);
        Require(restored.WorkspaceId == before.Context.WorkspaceId && restored.ViewKey != before.Context.ViewKey &&
            desktop.Process.Id != before.Pid && restored.ActiveToolId == "registers",
            "The restarted process did not restore its workspace and Registers selection with a fresh view.");
        await desktop.RunUiCommandAsync("verify-float", token).ConfigureAwait(false);
        await desktop.RunUiCommandAsync("reattach-emulator", token).ConfigureAwait(false);
        var attached = await ReadSelectedSessionAsync(client, before.RootId, token).ConfigureAwait(false);
        Require(attached == before.Session, "The restored desktop attached to a different UAE guest.");
        await desktop.CloseAsync(input: null, token).ConfigureAwait(false);
        await desktop.WaitForExitAsync(token).ConfigureAwait(false);
        Require(!File.Exists(path), "The restarted desktop retained its attachment descriptor.");
        return desktop.Process.Id;
    }

    private static async Task<SessionIdentity> ReadSelectedSessionAsync(McpClient client, Guid rootId, CancellationToken token)
    {
        var observed = await client.CallToolAsync("project_list_emulator_sessions",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["rootId"] = rootId }, cancellationToken: token).ConfigureAwait(false);
        Require(Code(observed) == "ok", $"The selected project sessions could not be listed: {observed.StructuredContent}.");
        var entry = observed.StructuredContent!.Value.GetProperty("data").EnumerateArray().Single();
        var state = entry.GetProperty("state").Deserialize<SessionState>(WireJson.Options)!;
        Require(entry.GetProperty("selected").GetBoolean() && state.Execution == ExecutionStatus.Running &&
            state.Lifecycle == SessionLifecycle.Connected, "The selected native session was not running.");
        return state.Identity;
    }

    private static void VerifySavedFloat(string folder)
    {
        var saved = new LayoutStore(Path.Combine(folder, "layout.json")).Load();
        Require(saved is { ActiveTool: "registers", Floating.Length: 1 } &&
            ContainsPane(saved.Floating[0].Content, "registers") && !ContainsPane(saved.Main.Content, "registers"),
            "The saved production layout did not retain Registers in its separate window.");
    }

    private static bool ContainsPane(DockNode node, string id) =>
        string.Equals(node.Id, id, StringComparison.Ordinal) || node.Children?.Any(child => ContainsPane(child, id)) == true;

    private sealed record ClosedDesktop(int Pid, WorkbenchAddress Context, Guid RootId, SessionIdentity Session);
}
