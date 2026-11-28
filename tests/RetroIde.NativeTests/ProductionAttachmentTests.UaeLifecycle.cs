using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using RetroIde.Application;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using RetroIde.Mcp;
using RetroIde.Mcp.Stdio;

namespace RetroIde.NativeTests;

internal static partial class ProductionAttachmentTests
{
    private const string SessionListTool = "project_list_emulator_sessions";

    /// <summary>TEST-RETRO-002#verify-ac-capability-negotiation; TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-015#ac-test-mcp-same-instance.</summary>
    internal static async Task RunLiveUaeLifecycleAsync()
    {
        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
            ?? throw new InvalidOperationException("The native UAE lifecycle fixture is required.");
        var scratch = Directory.CreateTempSubdirectory("retro-ide-uae-lifecycle-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(95));
        var token = timeout.Token;
        try
        {
            await using var primary = await LaunchObservedDesktopAsync(fixture, scratch.CreateSubdirectory("primary"), token).ConfigureAwait(false);
            await using var sibling = await LaunchObservedDesktopAsync(fixture, scratch.CreateSubdirectory("sibling"), token).ConfigureAwait(false);
            Require(primary.Identity != sibling.Identity, "The native desktops did not launch independent guests.");
            await VerifyDesktopLifecycleAsync(fixture, primary, sibling, token).ConfigureAwait(false);
            await primary.VerifyClosedAsync(token).ConfigureAwait(false);
            await sibling.VerifyClosedAsync(token).ConfigureAwait(false);
            Console.WriteLine($"Native UAE desktop, HTTP and stdio agreed on lifecycle for faulted {primary.Identity.InstanceId:D} and independent {sibling.Identity.InstanceId:D}.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task VerifyDesktopLifecycleAsync(string fixture, ObservedUaeDesktop primary, ObservedUaeDesktop sibling, CancellationToken token)
    {
        var first = primary.Identity.InstanceId;
        var second = sibling.Identity.InstanceId;
        var initial = await primary.ObserveAsync("connected", SessionLifecycle.Connected, error: null, token).ConfigureAwait(false);
        await LiveUaeEventRecoveryTests.ChangeRouteAsync(fixture, first, "events", token).ConfigureAwait(false);
        var feed = await primary.ObserveAsync("feed", SessionLifecycle.Connected, AdapterErrorCodes.EventStreamUnavailable, token).ConfigureAwait(false);
        Require(feed.Cursor == initial.Cursor && feed.StateRevision == initial.StateRevision, "The event outage changed the accepted state cursor.");
        await LiveUaeEventRecoveryTests.ChangeRouteAsync(fixture, first, "open", token).ConfigureAwait(false);
        var recovered = await primary.ObserveAsync("connected", SessionLifecycle.Connected, error: null, token).ConfigureAwait(false);
        Require(recovered.Cursor == initial.Cursor, "Recovery of the event feed fabricated a native revision.");
        await LiveUaeEventRecoveryTests.ChangeRouteAsync(fixture, first, "events", token).ConfigureAwait(false);
        await primary.ObserveAsync("feed", SessionLifecycle.Connected, AdapterErrorCodes.EventStreamUnavailable, token).ConfigureAwait(false);
        await LiveUaeEventRecoveryTests.StopFixtureWorkerAsync(fixture, first, token).ConfigureAwait(false);
        var faulted = await primary.ObserveAsync("faulted", SessionLifecycle.Faulted, error: null, token).ConfigureAwait(false);
        Require(faulted.Cursor.Sequence > initial.Cursor.Sequence && faulted.StateRevision > initial.StateRevision &&
            faulted.Execution == ExecutionStatus.Stopped, "The native worker fault did not advance its authoritative state.");

        var running = await sibling.ObserveAsync("connected", SessionLifecycle.Connected, error: null, token).ConfigureAwait(false);
        Require(running.Execution == ExecutionStatus.Running, "Stopping the first native worker affected its sibling.");
        await LiveUaeEventRecoveryTests.ChangeRouteAsync(fixture, second, "host", token).ConfigureAwait(false);
        var lost = await sibling.ObserveAsync("disconnected", SessionLifecycle.Disconnected, AdapterErrorCodes.Disconnected, token).ConfigureAwait(false);
        Require(lost.Cursor == running.Cursor && lost.StateRevision == running.StateRevision &&
            lost.Execution == ExecutionStatus.Unknown && lost.Capabilities.Items.IsEmpty, "Host loss should withdraw the sibling's current state.");
        var stillFaulted = await primary.ObserveAsync("faulted", SessionLifecycle.Faulted, error: null, token).ConfigureAwait(false);
        Require(stillFaulted.Cursor == faulted.Cursor && stillFaulted.StateRevision == faulted.StateRevision &&
            stillFaulted.Execution == faulted.Execution,
            "The sibling transport outage changed the first worker's disposition.");
        await LiveUaeEventRecoveryTests.ChangeRouteAsync(fixture, second, "open", token).ConfigureAwait(false);
    }

    private static async Task<ObservedUaeDesktop> LaunchObservedDesktopAsync(string fixture, DirectoryInfo root, CancellationToken token)
    {
        var project = root.CreateSubdirectory("project");
        var data = root.CreateSubdirectory("desktop");
        await LiveUaeWorkbenchTests.PrepareAsync(fixture, project, data, token).ConfigureAwait(false);
        var desktop = new Desktop(data.FullName, remoteControl: true, captureCommands: true);
        HttpClient? transport = null;
        McpClient? direct = null;
        McpClient? stdio = null;
        try
        {
            var path = await desktop.WaitForAttachmentAsync(token).ConfigureAwait(false);
            var descriptor = AttachmentDescriptor.Read(path);
            transport = descriptor.CreateHttpClient();
            direct = await ConnectAsync(descriptor, transport, token).ConfigureAwait(false);
            stdio = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Command = Dotnet,
                Arguments = [typeof(BridgeEntryPoint).Assembly.Location, path],
            }), cancellationToken: token).ConfigureAwait(false);
            var projectId = await OpenNativeProjectAsync(direct, project.FullName, token).ConfigureAwait(false);
            await desktop.RunUiCommandAsync("start-debugging", token).ConfigureAwait(false);
            var identity = await ReadSelectedSessionAsync(direct, projectId, token).ConfigureAwait(false);
            return new(desktop, transport, direct, stdio, path, projectId, identity);
        }
        catch
        {
            if (stdio is not null)
                await stdio.DisposeAsync().ConfigureAwait(false);
            if (direct is not null)
                await direct.DisposeAsync().ConfigureAwait(false);
            transport?.Dispose();
            await desktop.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class ObservedUaeDesktop(Desktop desktop, HttpClient transport, McpClient direct, McpClient stdio,
        string descriptor, Guid rootId, SessionIdentity identity) : IAsyncDisposable
    {
        private readonly Dictionary<string, object?> _project = new(StringComparer.Ordinal) { ["rootId"] = rootId };
        internal SessionIdentity Identity => identity;

        internal async Task<SessionState> ObserveAsync(string visible, SessionLifecycle lifecycle, string? error, CancellationToken token)
        {
            await desktop.RunUiCommandAsync($"observe-session {identity.InstanceId:D} {visible}", token).ConfigureAwait(false);
            var overHttp = await ReadEntryAsync(direct, token).ConfigureAwait(false);
            var overStdio = await ReadEntryAsync(stdio, token).ConfigureAwait(false);
            Require(JsonElement.DeepEquals(overHttp, overStdio),
                $"HTTP and stdio described different native session snapshots for {visible}: HTTP {overHttp}, stdio {overStdio}.");
            var state = overHttp.GetProperty("state").Deserialize<SessionState>(WireJson.Options)!;
            var received = overHttp.TryGetProperty("observationErrorCode", out var observation) ? observation.GetString() : null;
            Require(state.Identity == identity && state.Cursor.Session == identity && state.Lifecycle == lifecycle &&
                string.Equals(error, received, StringComparison.Ordinal) && overHttp.GetProperty("selected").GetBoolean(),
                $"The rendered {visible} disposition did not match both scoped MCP snapshots for {identity.InstanceId:D}: {overHttp}.");
            Console.WriteLine($"Native UAE {identity.InstanceId:D} {visible} agrees on desktop, HTTP and stdio at revision {state.StateRevision} cursor {state.Cursor.Sequence}.");
            return state;
        }

        private async Task<JsonElement> ReadEntryAsync(McpClient client, CancellationToken token)
        {
            var result = await client.CallToolAsync(SessionListTool, _project, cancellationToken: token).ConfigureAwait(false);
            Require(Code(result) == "ok", $"The authorized attachment could not read its native session: {result.StructuredContent}.");
            return result.StructuredContent!.Value.GetProperty("data").EnumerateArray().Single();
        }

        internal async Task VerifyClosedAsync(CancellationToken token)
        {
            await desktop.CloseAsync(input: null, token).ConfigureAwait(false);
            await desktop.WaitForExitAsync(token).ConfigureAwait(false);
            Require(!File.Exists(descriptor), "The closed native desktop retained its descriptor.");
            foreach (var client in new[] { direct, stdio })
            {
                try
                {
                    var result = await client.CallToolAsync(SessionListTool, _project, cancellationToken: token).ConfigureAwait(false);
                    Require(result.IsError == true && result.StructuredContent is null, "A retired desktop still exposed native session data.");
                }
                catch (Exception error) when (error is McpException or HttpRequestException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (transport)
            {
                await stdio.DisposeAsync().ConfigureAwait(false);
                await direct.DisposeAsync().ConfigureAwait(false);
                await desktop.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
