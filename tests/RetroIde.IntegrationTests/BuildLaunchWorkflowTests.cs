using System.Text.Json;
using Avalonia.Headless.XUnit;
using ModelContextProtocol.Client;
using RetroIde.Mcp;
using RetroIde.Workbench;
using Xunit;

namespace RetroIde.IntegrationTests;

/// <summary>Verifies the workbench build and debug-launch commands through the live dispatcher.</summary>
public sealed class BuildLaunchWorkflowTests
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
            var settings = project.CreateSubdirectory(".retroide");
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "build.ps1"),
                "[IO.File]::WriteAllText('build-receipt.txt', 'configured project built')", token);
            await File.WriteAllTextAsync(Path.Combine(settings.FullName, "build.json"), JsonSerializer.Serialize(new
            {
                version = 1,
                executable = "pwsh",
                arguments = new[] { "-NoProfile", "-NonInteractive", "-File", "./build.ps1" },
            }), token);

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
}
