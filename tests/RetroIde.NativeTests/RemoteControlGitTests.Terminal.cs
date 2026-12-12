using System.Text;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Iciclecreek.Terminal;
using RetroIde.Testing;
using RetroIde.Workbench;

namespace RetroIde.NativeTests;

internal static partial class RemoteControlGitTests
{
    private static async Task VerifyTerminalAsync(WorkbenchWindow window, WorkbenchSession session, GitWorktreeFixture sample)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        const string commandId = "git.terminal.open.pane";
        var worktree = session.SourceControl.Repository?.WorktreePath ?? throw new InvalidOperationException("Select a Git worktree.");
        var head = (await sample.GitAsync(worktree, token, "rev-parse", "--short", "HEAD").ConfigureAwait(true)).Trim();
        (await FindAsync<Button>(window, commandId, token).ConfigureAwait(true)).BringIntoView();
        await WorkbenchRemoteControl.ClickAsync(window, commandId).ConfigureAwait(true);
        await (session.SourceControl.OpenTerminalCommand.ExecutionTask ??
            throw new InvalidOperationException("Source Control did not dispatch Open Repository Terminal.")).WaitAsync(token).ConfigureAwait(true);
        var terminal = await FindAsync<TerminalControl>(window, TerminalSurface.AutomationId, token).ConfigureAwait(true);
        while (!terminal.IsLive)
            await Task.Delay(20, token).ConfigureAwait(true);
        var document = (ShellDocument)terminal.DataContext!;
        var view = document.GitTerminal ?? throw new InvalidOperationException("The terminal has no registered document view.");
        var rendered = new StringBuilder();
        terminal.OutputReceived += (_, args) => rendered.Append(args.Output);
        const string command = "git rev-parse --short HEAD";
        await terminal.SendInputAsync(command + "\r", token).ConfigureAwait(true);
        try
        {
            while (!rendered.ToString().Contains(head, StringComparison.Ordinal))
                await Task.Delay(20, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            var snapshot = view.Terminal.Read(0, 16 * 1024);
            var observed = Encoding.UTF8.GetString(snapshot.Bytes);
            var focused = terminal.GetVisualDescendants().OfType<TerminalView>().Any(static child => child.IsFocused);
            throw new TimeoutException($"The repository terminal did not render Git output. " +
                $"Focus={focused}; command echoed={observed.Contains(command, StringComparison.Ordinal)}; " +
                $"Git output in PTY={observed.Contains(head, StringComparison.Ordinal)}; " +
                $"cursor position requested={observed.Contains("\u001b[6n", StringComparison.Ordinal)}; PTY bytes={snapshot.Bytes.Length}.", error);
        }

        session.Layout.Factory.CloseDockable(document);
        await view.Terminal.WaitForExitAsync(token).ConfigureAwait(true);
        if (session.Documents.FindTerminal(view.ViewKey) is not null)
            throw new InvalidOperationException("The closed terminal document retained its registration.");
        Console.WriteLine("The terminal control sent the complete command directly and rendered the returned Git output.");
    }
}
