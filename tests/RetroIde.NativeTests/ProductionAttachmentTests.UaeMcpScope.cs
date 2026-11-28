using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RetroIde.Application;
using RetroIde.Emulation;
using RetroIde.Mcp;
using RetroIde.Mcp.Stdio;

namespace RetroIde.NativeTests;

internal static partial class ProductionAttachmentTests
{
    /// <summary>TEST-RETRO-002#verify-ac-build-launch; TEST-RETRO-015#ac-test-mcp-same-instance.</summary>
    internal static async Task RunLiveUaeMcpScopeAsync()
    {
        var fixture = Environment.GetEnvironmentVariable("RETRO_IDE_UAE_TEST_ROOT")
            ?? throw new InvalidOperationException("The installed UAE MCP scope fixture is required.");
        var scratch = Directory.CreateTempSubdirectory("retro-ide-uae-mcp-projects-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(95));
        var token = timeout.Token;
        try
        {
            var failing = scratch.CreateSubdirectory("failing");
            var healthy = scratch.CreateSubdirectory("healthy");
            var data = scratch.CreateSubdirectory("desktop");
            await LiveUaeWorkbenchTests.PrepareAsync(fixture, failing, data, token).ConfigureAwait(false);
            await LiveUaeWorkbenchTests.PrepareAsync(fixture, healthy, data, token).ConfigureAwait(false);
            await using var desktop = new Desktop(data.FullName, remoteControl: true, captureCommands: true);
            var path = await desktop.WaitForAttachmentAsync(token).ConfigureAwait(false);
            var attachment = AttachmentDescriptor.Read(path);
            using var transport = attachment.CreateHttpClient();
            await using var http = await ConnectAsync(attachment, transport, token).ConfigureAwait(false);
            await using var stdio = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Command = Dotnet, Arguments = [typeof(BridgeEntryPoint).Assembly.Location, path],
            }), cancellationToken: token).ConfigureAwait(false);

            var rejectedRoot = await OpenNativeProjectAsync(http, failing.FullName, token).ConfigureAwait(false);
            var runningRoot = await OpenNativeProjectAsync(http, healthy.FullName, token).ConfigureAwait(false);
            var opened = await StartForRootAsync(http, runningRoot, token).ConfigureAwait(false);
            Require(Code(opened) == "ok", $"The healthy project did not launch through the real binding: {opened.StructuredContent}.");
            var running = await ReadSelectedSessionAsync(http, runningRoot, token).ConfigureAwait(false);
            await desktop.RunUiCommandAsync($"observe-session {running.InstanceId:D} connected", token).ConfigureAwait(false);
            await RejectUaeProfileAsync(fixture, failing.FullName, token).ConfigureAwait(false);

            var first = await ExpectUaeRejectionAsync(http, rejectedRoot, token).ConfigureAwait(false);
            var second = await ExpectUaeRejectionAsync(stdio, rejectedRoot, token).ConfigureAwait(false);
            Require(string.Equals(first.Summary, second.Summary, StringComparison.Ordinal) && first.Operation != second.Operation,
                "The two MCP transports did not report the same scoped provider error with distinct operation IDs.");
            foreach (var client in new[] { http, stdio })
            {
                var rows = await client.CallToolAsync(SessionListTool, new Dictionary<string, object?>(StringComparer.Ordinal)
                    { ["rootId"] = rejectedRoot }, cancellationToken: token).ConfigureAwait(false);
                Require(Code(rows) == "ok" && rows.StructuredContent!.Value.GetProperty("data").GetArrayLength() == 0,
                    "The project whose launch was rejected could read the other project's guest.");
                Require(await ReadSelectedSessionAsync(client, runningRoot, token).ConfigureAwait(false) == running,
                    "The running project lost or changed the guest it already owned.");
            }
            await desktop.RunUiCommandAsync($"observe-session {running.InstanceId:D} connected", token).ConfigureAwait(false);
            await desktop.CloseAsync(input: null, token).ConfigureAwait(false);
            await desktop.WaitForExitAsync(token).ConfigureAwait(false);
            Console.WriteLine($"HTTP {first.Operation:D} and stdio {second.Operation:D} agreed on invalid_argument for project {rejectedRoot:D}; project {runningRoot:D} retained UAE {running.InstanceId:D} in the same workbench.");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task<CallToolResult> StartForRootAsync(McpClient client, Guid root, CancellationToken token)
    {
        var context = await ReadContextAsync(client, token).ConfigureAwait(false);
        return await client.CallToolAsync("project_start_debugging", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["context"] = JsonSerializer.SerializeToElement(context, WireJson.Options), ["rootId"] = root,
        }, cancellationToken: token).ConfigureAwait(false);
    }

    private static async Task<(Guid Operation, string Summary)> ExpectUaeRejectionAsync(McpClient client, Guid root, CancellationToken token)
    {
        var result = await StartForRootAsync(client, root, token).ConfigureAwait(false);
        Require(Code(result) == AdapterErrorCodes.InvalidArgument, $"The installed UAE binding returned a different error: {result.StructuredContent}.");
        var reply = result.StructuredContent!.Value;
        var summary = reply.GetProperty("summary").GetString()!;
        var operation = reply.GetProperty("operationId").GetGuid();
        var data = reply.GetProperty("data");
        Require(summary.Contains("devices[5]", StringComparison.Ordinal) && operation != Guid.Empty &&
            (!data.TryGetProperty("session", out var session) || session.ValueKind == JsonValueKind.Null) &&
            (!data.TryGetProperty("outstandingLaunch", out var outstanding) || outstanding.ValueKind == JsonValueKind.Null),
            "The rejected profile did not report the expected device or exposed unrelated session data.");
        return (operation, summary);
    }

    private static async Task RejectUaeProfileAsync(string fixture, string project, CancellationToken token)
    {
        var profileName = LiveUaeProfileRetryTests.ProfileFile;
        var profileFile = Path.Combine(project, profileName);
        var original = await File.ReadAllTextAsync(Path.Combine(fixture, profileName), token).ConfigureAwait(false);
        var invalid = JsonNode.Parse(original)!;
        invalid["devices"]![5] = "missing-audio";
        await File.WriteAllTextAsync(profileFile, invalid.ToJsonString(), token).ConfigureAwait(false);
        var connections = Path.Combine(fixture, "connection.json");
        var configured = JsonNode.Parse(await File.ReadAllTextAsync(connections, token).ConfigureAwait(false))!;
        configured["profiles"]!["UAE40-v1"] = profileFile.Replace('\\', '/');
        await File.WriteAllTextAsync(connections, configured.ToJsonString(), token).ConfigureAwait(false);
    }
}
