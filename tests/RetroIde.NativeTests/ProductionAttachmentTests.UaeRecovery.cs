using System.Text.Json;
using ModelContextProtocol.Client;
using RetroIde.Application;
using RetroIde.Application.Emulators;
using RetroIde.Mcp;
using RetroIde.Mcp.Stdio;

namespace RetroIde.NativeTests;

internal static partial class ProductionAttachmentTests
{
    private const string UnconfirmedLaunchTool = "project_list_unconfirmed_emulator_launches";

    /// <summary>TEST-RETRO-002#verify-ac-session-controls; TEST-RETRO-015#ac-test-mcp-scope.</summary>
    internal static async Task VerifyNativeLaunchRecoveryAsync(string data, string project, Guid worker, CancellationToken token,
        bool verifyBlockedRetry = false)
    {
        await using var desktop = new Desktop(data, remoteControl: true, captureCommands: true);
        var path = await desktop.WaitForAttachmentAsync(token).ConfigureAwait(false);
        var descriptor = AttachmentDescriptor.Read(path);
        using var http = descriptor.CreateHttpClient();
        await using var client = await ConnectAsync(descriptor, http, token).ConfigureAwait(false);
        await using var stdio = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Command = Dotnet,
            Arguments = [typeof(BridgeEntryPoint).Assembly.Location, path],
        }), cancellationToken: token).ConfigureAwait(false);
        var projectId = await OpenNativeProjectAsync(client, project, token).ConfigureAwait(false);
        Dictionary<string, object?> input = new(StringComparer.Ordinal) { ["rootId"] = projectId };
        var overHttp = await ReadUnconfirmedLaunchesAsync(client, input, token).ConfigureAwait(false);
        var overStdio = await ReadUnconfirmedLaunchesAsync(stdio, input, token).ConfigureAwait(false);
        Require(JsonElement.DeepEquals(overHttp, overStdio), "The reopened native desktop and both transports disagreed on the recovery receipt.");
        var receipt = overHttp.EnumerateArray().Single().Deserialize<UnconfirmedLaunchStore.Receipt>(WireJson.Options)!;
        Require(receipt.OperationId != Guid.Empty && receipt.Session.InstanceId == worker &&
            string.Equals(receipt.Session.AdapterId, "uae-developer", StringComparison.Ordinal),
            "The recovery receipt did not identify the retired operation's actual UAE instance.");
        if (verifyBlockedRetry)
        {
            foreach (var transport in new[] { client, stdio })
            {
                var blocked = await StartForRootAsync(transport, projectId, token).ConfigureAwait(false);
                Require(Code(blocked) == "unknown_outcome" &&
                    blocked.StructuredContent!.Value.GetProperty("data").GetProperty("outstandingLaunch").GetProperty("instanceId").GetGuid() == worker,
                    $"A retry did not identify the unreconciled UAE worker: {blocked.StructuredContent}.");
            }
            Console.WriteLine($"HTTP and stdio blocked a second launch while UAE {worker:D} was running.");
        }
        input["rootId"] = Guid.NewGuid();
        var denied = await stdio.CallToolAsync(UnconfirmedLaunchTool, input, cancellationToken: token).ConfigureAwait(false);
        Require(Code(denied) == "project_not_open", "A different root could read the retired launch.");
        await desktop.CloseAsync(input: null, token).ConfigureAwait(false);
        await desktop.WaitForExitAsync(token).ConfigureAwait(false);
        Console.WriteLine($"Native UAE recovered launch {receipt.OperationId:D} for surviving instance {receipt.Session.InstanceId:D} over HTTP and stdio.");
    }

    private static async Task<JsonElement> ReadUnconfirmedLaunchesAsync(McpClient client, Dictionary<string, object?> input, CancellationToken token)
    {
        var result = await client.CallToolAsync(UnconfirmedLaunchTool, input, cancellationToken: token).ConfigureAwait(false);
        Require(Code(result) == "ok", $"The new registration could not read the recovery receipt: {result.StructuredContent}.");
        return result.StructuredContent!.Value.GetProperty("data");
    }
}
