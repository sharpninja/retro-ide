using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using RetroIde.Testing;
using RetroIde.Workbench;

namespace RetroIde.NativeTests;

internal static class RemoteControlBuildTests
{
    internal static async Task RunAsync(CancellationTokenSource finished)
    {
        try { await VerifyAsync().ConfigureAwait(true); }
        finally { finished.Cancel(); }
    }

    /// <summary>TEST-RETRO-002#verify-ac-build-launch. Exercise the installed desktop backend without physical input.</summary>
    internal static async Task VerifyAsync()
    {
        var project = Directory.CreateTempSubdirectory("retro-ide-native-build-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try
        {
            await WriteProjectAsync(project, timeout.Token).ConfigureAwait(true);
            using var session = new WorkbenchSession(Guid.NewGuid());
            var window = new WorkbenchWindow(session);
            window.Show();
            try
            {
                if (!session.Layout.Focus("explorer"))
                    throw new InvalidOperationException("The native Project Explorer could not receive focus.");
                session.ExplorerView.PickDirectoryAsync = _ => Task.FromResult<string?>(project.FullName);
                await RemoteControlWorkflowTests.ClickAsync(window, "workspace.open-project.toolbar", timeout.Token).ConfigureAwait(true);
                await UntilAsync(() => session.View.BuildProjectCommand.CanExecute(null), timeout.Token).ConfigureAwait(true);
                await VerifyBuildAsync(window, session, project, timeout.Token).ConfigureAwait(true);
                var backend = window.TryGetPlatformHandle()?.HandleDescriptor
                    ?? throw new InvalidOperationException("The native build workflow did not open a platform window.");
                Console.WriteLine($"RemoteControl verified Build Project, scoped Wait, and source diagnostics on {backend}. No desktop input was used.");
            }
            finally { window.Close(); }
        }
        finally { project.Delete(recursive: true); }
    }

    private static async Task VerifyBuildAsync(WorkbenchWindow window, WorkbenchSession session, DirectoryInfo project, CancellationToken token)
    {
        var buildButton = window.GetVisualDescendants().OfType<Button>().Single(button =>
            string.Equals(AutomationProperties.GetAutomationId(button), "project.build.toolbar", StringComparison.Ordinal));
        var area = (Grid)buildButton.GetVisualParent()!;
        var overlay = area.Children.OfType<Border>().Single();
        var resume = Path.Combine(project.FullName, "resume-build");
        var selectedDocument = session.Layout.SelectedDocumentId;
        var invocation = WorkbenchRemoteControl.ClickAsync(window, "project.build.toolbar");
        try
        {
            await UntilAsync(() => File.Exists(Path.Combine(project.FullName, "build-started")), token).ConfigureAwait(true);
            if (!overlay.IsEffectivelyVisible || !string.Equals(overlay.Cursor?.ToString(), "Wait", StringComparison.Ordinal) ||
                buildButton.IsEffectivelyEnabled || !session.View.FocusCommand.CanExecute(null))
                throw new InvalidOperationException("The running build failed to scope the native Wait cursor.");
        }
        finally
        {
            await File.WriteAllTextAsync(resume, "continue", CancellationToken.None).ConfigureAwait(true);
            await invocation.WaitAsync(token).ConfigureAwait(true);
            if (session.View.BuildProjectCommand.ExecutionTask is { } running)
                await running.WaitAsync(token).ConfigureAwait(true);
        }

        var problem = session.ProblemsView.Items.Single();
        if (overlay.IsEffectivelyVisible || !buildButton.IsEffectivelyEnabled ||
            !string.Equals(session.View.LastResult?.Code, "project_build_failed", StringComparison.Ordinal) ||
            !string.Equals(selectedDocument, session.Layout.SelectedDocumentId, StringComparison.Ordinal) ||
            !problem.Detail.Contains("B101", StringComparison.Ordinal))
            throw new InvalidOperationException("The build did not restore the toolbar and publish its source diagnostic.");

        session.ProblemsView.SelectedProblem = problem;
        await session.ProblemsView.OpenProblemCommand.ExecuteAsync(null).WaitAsync(token).ConfigureAwait(true);
        if (!string.Equals(session.Layout.CurrentSource?.RelativePath, "main.asm", StringComparison.Ordinal))
            throw new InvalidOperationException("The build diagnostic did not navigate to the registered source tab.");
    }

    private static async Task WriteProjectAsync(DirectoryInfo project, CancellationToken token)
    {
        var settings = project.CreateSubdirectory(".retroide");
        await File.WriteAllTextAsync(Path.Combine(project.FullName, "main.asm"), "bad opcode", token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(project.FullName, "build.ps1"),
            """
            [IO.File]::WriteAllText('build-started', 'ready')
            for ($i = 0; $i -lt 160 -and !(Test-Path 'resume-build'); $i++) { Start-Sleep -Milliseconds 50 }
            [Console]::Error.WriteLine('main.asm(1,1): error B101: Bad instruction')
            exit 7
            """, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(settings.FullName, "build.json"), JsonSerializer.Serialize(new
        {
            version = 1,
            executable = "pwsh",
            arguments = new[] { "-NoProfile", "-NonInteractive", "-File", "build.ps1" },
        }), token).ConfigureAwait(false);
    }

    private static async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
            await Task.Delay(25, token).ConfigureAwait(true);
    }
}
