using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using RetroIde.Application;
using RetroIde.Emulation;
using RetroIde.Mcp;

namespace RetroIde.NativeTests;

internal static partial class ProductionAttachmentTests
{
    /// <summary>TEST-RETRO-001#verify-ac-behavior-desktop-2; TEST-RETRO-002#verify-ac-session-controls.</summary>
    internal static async Task RunLiveUaeIsolationAsync()
    {
        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
            ?? throw new InvalidOperationException("The native UAE isolation fixture is required.");
        var scratch = Directory.CreateTempSubdirectory("retro-ide-uae-isolation-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(105));
        var token = timeout.Token;
        try
        {
            var project = scratch.CreateSubdirectory("project");
            var data = scratch.CreateSubdirectory("desktop");
            var (preset, _) = await LiveUaeWorkbenchTests.PrepareAsync(fixture, project, data, token).ConfigureAwait(false);
            var before = await FaultSiblingAndCloseAsync(fixture, data, project, token).ConfigureAwait(false);
            VerifySavedFloat(data.FullName);
            var log = Path.Combine(fixture, "host-state", "instances", $"instance-{before.Faulted.Identity.InstanceId:N}",
                "diagnostics", "worker.stderr.log");
            var originalDiagnostics = await File.ReadAllTextAsync(log, token).ConfigureAwait(false);
            Require(originalDiagnostics.Contains("live emulator exited unexpectedly", StringComparison.Ordinal),
                "The faulted instance did not retain native worker diagnostics.");

            var marker = Path.Combine(project.FullName, "build-complete");
            Require(File.Exists(marker), "The two native instances did not start through the project build.");
            File.Delete(marker);
            await WriteReconnectPresetsAsync(project, preset, before, token).ConfigureAwait(false);
            await RestoreUaeMatrixAsync(data, before, token).ConfigureAwait(false);
            Require(!File.Exists(marker), "The reopened two-instance workbench ran the build during reattachment.");
            Require(string.Equals(originalDiagnostics, await File.ReadAllTextAsync(log, token).ConfigureAwait(false), StringComparison.Ordinal),
                "Reconnecting replaced the faulted worker's diagnostics.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task<IsolatedUaeInstances> FaultSiblingAndCloseAsync(string fixture, DirectoryInfo data, DirectoryInfo project,
        CancellationToken token)
    {
        await using var desktop = new Desktop(data.FullName, remoteControl: true, captureCommands: true);
        var path = await desktop.WaitForAttachmentAsync(token).ConfigureAwait(false);
        var descriptor = AttachmentDescriptor.Read(path);
        using var transport = descriptor.CreateHttpClient();
        await using var client = await ConnectAsync(descriptor, transport, token).ConfigureAwait(false);
        var root = await OpenNativeProjectAsync(client, project.FullName, token).ConfigureAwait(false);
        await desktop.RunUiCommandAsync("start-debugging", token).ConfigureAwait(false);
        var first = await ReadSelectedSessionAsync(client, root, token).ConfigureAwait(false);
        await desktop.RunUiCommandAsync("start-debugging", token).ConfigureAwait(false);
        var instances = await ReadUaeMatrixAsync(client, root, token).ConfigureAwait(false);
        var second = instances.Single(item => item.Identity != first).Identity;
        Require(instances.Length == 2 && instances.All(item => item.Execution == ExecutionStatus.Running),
            "The workbench did not create two independent running guests.");
        await LiveUaeEventRecoveryTests.StopFixtureWorkerAsync(fixture, second.InstanceId, token).ConfigureAwait(false);
        await desktop.RunUiCommandAsync($"observe-session {second.InstanceId:D} faulted", token).ConfigureAwait(false);
        var afterFault = await ReadUaeMatrixAsync(client, root, token).ConfigureAwait(false);
        var healthy = afterFault.Single(item => item.Identity == first);
        var faulted = afterFault.Single(item => item.Identity == second);
        Require(healthy.Lifecycle == SessionLifecycle.Connected && healthy.Execution == ExecutionStatus.Running &&
            faulted.Lifecycle == SessionLifecycle.Faulted && faulted.Execution == ExecutionStatus.Stopped,
            "The workbench did not preserve the healthy guest when its sibling faulted.");

        await desktop.RunUiCommandAsync("float-registers", token).ConfigureAwait(false);
        var context = await ReadContextAsync(client, token).ConfigureAwait(false);
        if (!string.Equals(context.ActiveToolId, "registers", StringComparison.Ordinal))
            context = await FocusAsync(client, context, "registers", token).ConfigureAwait(false);
        await desktop.CloseAsync(input: null, token).ConfigureAwait(false);
        await desktop.WaitForExitAsync(token).ConfigureAwait(false);
        Require(!File.Exists(path), "The retired workbench retained the attachment descriptor.");
        return new(desktop.Process.Id, context.WorkspaceId, context.ViewKey, root, healthy, faulted);
    }

    private static async Task WriteReconnectPresetsAsync(DirectoryInfo project, JsonObject preset, IsolatedUaeInstances before,
        CancellationToken token)
    {
        var settings = Path.Combine(project.FullName, ".retroide");
        var presets = Directory.CreateDirectory(Path.Combine(settings, "presets"));
        foreach (var (name, state) in new[] { ("uae-healthy", before.Healthy), ("uae-faulted", before.Faulted) })
        {
            var target = preset.DeepClone().AsObject();
            target["id"] = name;
            var connection = target["connection"]!.AsObject();
            connection["mode"] = "attach";
            connection["settings"] = new JsonObject { ["instanceId"] = state.Identity.InstanceId.ToString("D") };
            await File.WriteAllTextAsync(Path.Combine(presets.FullName, name + ".json"), target.ToJsonString(), token).ConfigureAwait(false);
        }
        File.Copy(Path.Combine(presets.FullName, "uae-healthy.json"), Path.Combine(settings, "launch.json"), overwrite: true);
    }

    private static async Task RestoreUaeMatrixAsync(DirectoryInfo data, IsolatedUaeInstances before, CancellationToken token)
    {
        await using var desktop = new Desktop(data.FullName, remoteControl: true, captureCommands: true);
        var path = await desktop.WaitForAttachmentAsync(token).ConfigureAwait(false);
        var descriptor = AttachmentDescriptor.Read(path);
        using var transport = descriptor.CreateHttpClient();
        await using var client = await ConnectAsync(descriptor, transport, token).ConfigureAwait(false);
        var restored = await ReadContextAsync(client, token).ConfigureAwait(false);
        Require(restored.WorkspaceId == before.Workspace && restored.ViewKey != before.View && desktop.Process.Id != before.Pid,
            "Reconnect did not restore the original workspace in a new desktop process.");
        await desktop.RunUiCommandAsync("verify-float", token).ConfigureAwait(false);
        await desktop.RunUiCommandAsync("reattach-emulator", token).ConfigureAwait(false);
        await desktop.RunUiCommandAsync($"observe-session {before.Healthy.Identity.InstanceId:D} connected", token).ConfigureAwait(false);

        await SelectFaultedUaePresetAsync(client, before.Root, token).ConfigureAwait(false);
        var context = await ReadContextAsync(client, token).ConfigureAwait(false);
        var opened = await client.CallToolAsync("project_reattach_emulator", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["context"] = JsonSerializer.SerializeToElement(context, WireJson.Options), ["rootId"] = before.Root,
        }, cancellationToken: token).ConfigureAwait(false);
        Require(Code(opened) == "ok",
            $"The restored desktop could not inspect the exact faulted UAE instance: {opened.StructuredContent}.");
        await desktop.RunUiCommandAsync($"observe-session {before.Faulted.Identity.InstanceId:D} faulted-details", token).ConfigureAwait(false);
        var after = await ReadUaeMatrixAsync(client, before.Root, token).ConfigureAwait(false);
        var faulted = after.Single(item => item.Identity == before.Faulted.Identity);
        Require(faulted.Capabilities.Items.IsEmpty && faulted.FaultDiagnostic?.StartsWith("worker process exited with code ",
            StringComparison.Ordinal) == true, "The recovered UAE worker did not expose its read-only diagnostic.");
        Require(after.Length == 2 && SameUaeSnapshot(before.Healthy, after.Single(item => item.Identity == before.Healthy.Identity)) &&
            SameUaeSnapshot(before.Faulted, faulted),
            "Reconnect changed an existing worker's disposition, revision or cursor.");
        Console.WriteLine($"Desktop {desktop.Process.Id} restored the layout and reconciled UAE workers {before.Healthy.Identity.InstanceId:D} (Running) and {before.Faulted.Identity.InstanceId:D} (Faulted).");
        await desktop.CloseAsync(input: null, token).ConfigureAwait(false);
        await desktop.WaitForExitAsync(token).ConfigureAwait(false);
    }

    private static async Task SelectFaultedUaePresetAsync(McpClient client, Guid root, CancellationToken token)
    {
        var presets = await client.CallToolAsync("emulator_list_launch_presets",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["rootId"] = root }, cancellationToken: token).ConfigureAwait(false);
        Require(Code(presets) == "ok", "The restored workspace could not list its reconnect presets.");
        var revision = presets.StructuredContent!.Value.GetProperty("data").GetProperty("activeRevision").GetString();
        var context = await ReadContextAsync(client, token).ConfigureAwait(false);
        var selected = await client.CallToolAsync("emulator_use_launch_preset", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["context"] = JsonSerializer.SerializeToElement(context, WireJson.Options), ["rootId"] = root,
            ["presetId"] = "uae-faulted", ["expectedRevision"] = revision,
        }, cancellationToken: token).ConfigureAwait(false);
        Require(Code(selected) == "ok", $"The faulted UAE preset could not be selected: {selected.StructuredContent}.");
    }

    private static async Task<SessionState[]> ReadUaeMatrixAsync(McpClient client, Guid root, CancellationToken token)
    {
        var result = await client.CallToolAsync(SessionListTool, new Dictionary<string, object?>(StringComparer.Ordinal) { ["rootId"] = root },
            cancellationToken: token).ConfigureAwait(false);
        Require(Code(result) == "ok", "The restored workspace could not read its UAE instances.");
        return result.StructuredContent!.Value.GetProperty("data").EnumerateArray()
            .Select(item => item.GetProperty("state").Deserialize<SessionState>(WireJson.Options)!).ToArray();
    }

    private static bool SameUaeSnapshot(SessionState old, SessionState current) => old.Identity == current.Identity &&
        old.StateRevision == current.StateRevision && old.Cursor == current.Cursor &&
        old.Lifecycle == current.Lifecycle && old.Execution == current.Execution;

    private sealed record IsolatedUaeInstances(int Pid, Guid Workspace, Guid View, Guid Root, SessionState Healthy, SessionState Faulted);
}
