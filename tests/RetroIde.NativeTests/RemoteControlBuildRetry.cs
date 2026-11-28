using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.RemoteControl.Protocol.V1;
using AvaloniaEdit;
using RetroIde.Workbench;
using static RetroIde.NativeTests.RemoteControlWorkflowTests;

namespace RetroIde.NativeTests;

internal static class RemoteControlBuildRetry
{
    private const string SourceFile = "main.asm";

    internal sealed record Instruction(string Opcode, string Typo, string Operand)
    {
        internal string Correct => Opcode + Operand;
        internal string Incorrect => Typo + Operand;
    }

    internal static Instruction M68k { get; } = new("move", "mvoe", ".l #1,d0");
    internal static Instruction C64 { get; } = new("ldx", "lxd", " #1");

    internal static async Task WriteProjectAsync(DirectoryInfo project, Instruction instruction, CancellationToken token)
    {
        await File.WriteAllTextAsync(Path.Combine(project.FullName, SourceFile), $"; Target fixture\n    {instruction.Correct}\n", token)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(project.FullName, "build.ps1"),
            $$"""
            $source = [IO.File]::ReadAllText('main.asm')
            if (!$source.Contains('    {{instruction.Correct}}', [StringComparison]::Ordinal)) {
                [Console]::Error.WriteLine('main.asm(2,5): error B101: Bad instruction')
                exit 7
            }
            [IO.File]::WriteAllText('build-complete', 'fixture built')
            """, token).ConfigureAwait(false);
    }

    internal static async Task VerifyAsync(WorkbenchWindow window, WorkbenchSession workbench, DirectoryInfo project,
        Instruction instruction, CancellationToken token)
    {
        if (!workbench.Layout.Focus("explorer"))
            throw new InvalidOperationException("The native Project Explorer could not open the build source.");
        var source = await OpenBuildSourceAsync(window, workbench, token).ConfigureAwait(true);
        var editor = await EditorAsync(window, source, token).ConfigureAwait(true);
        await EditAndSaveOpcodeAsync(window, source, editor, instruction.Opcode.Length, instruction.Typo, token).ConfigureAwait(true);
        var path = Path.Combine(project.FullName, SourceFile);
        if (!(await File.ReadAllTextAsync(path, token).ConfigureAwait(true)).Contains(instruction.Incorrect, StringComparison.Ordinal))
            throw new InvalidOperationException("The fixture did not save the incorrect instruction before starting the build.");

        await ClickAsync(window, "project.debug.start.toolbar", token).ConfigureAwait(true);
        var build = workbench.View.StartDebuggingCommand.ExecutionTask ?? throw new InvalidOperationException("The failed build did not dispatch.");
        await build.WaitAsync(token).ConfigureAwait(true);
        if (workbench.View.LastResult is not { Code: "project_build_failed" } ||
            File.Exists(Path.Combine(project.FullName, "build-complete")) || !ReferenceEquals(source, workbench.Layout.CurrentSource))
            throw new InvalidOperationException("The failed build advanced to the launch route or replaced the editor.");

        await OpenBuildDiagnosticAsync(window, workbench, source, token).ConfigureAwait(true);
        editor = await EditorAsync(window, source, token).ConfigureAwait(true);
        await WaitAsync(() => editor.TextArea.Caret is { Line: 2, Column: 5 }, "open the compiler's exact source location", token)
            .ConfigureAwait(true);
        await EditAndSaveOpcodeAsync(window, source, editor, instruction.Typo.Length, instruction.Opcode, token).ConfigureAwait(true);
        if (!(await File.ReadAllTextAsync(path, token).ConfigureAwait(true)).Contains(instruction.Correct, StringComparison.Ordinal))
            throw new InvalidOperationException("The fixture did not save the correction in the original editor.");
        Console.WriteLine("RemoteControl edited and saved main.asm, observed Start Debugging fail, used the rendered B101 row to return to line 2 column 5, and saved the correction in the same editor.");
    }

    private static async Task<DocumentViewModel> OpenBuildSourceAsync(WorkbenchWindow window, WorkbenchSession workbench, CancellationToken token)
    {
        var root = workbench.ExplorerView.TreeRoots.Single();
        var row = await FindAsync(window, (TreeViewItem item) => ReferenceEquals(item.DataContext, root), token).ConfigureAwait(true);
        row.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
        await WaitAsync(() => root.Children.Any(IsBuildSource), "browse the build source", token).ConfigureAwait(true);
        return await ActivateAsync(window, workbench, root.Children.Single(IsBuildSource), token).ConfigureAwait(true);
    }

    private static bool IsBuildSource(ExplorerTreeNode node) =>
        string.Equals(node.Address?.RelativePath, SourceFile, StringComparison.Ordinal);

    private static async Task OpenBuildDiagnosticAsync(WorkbenchWindow window, WorkbenchSession workbench,
        DocumentViewModel source, CancellationToken token)
    {
        if (!workbench.Layout.Focus("problems"))
            throw new InvalidOperationException("The workbench could not open the native Problems pane.");
        var rows = await FindAsync(window, (ListBox list) =>
            string.Equals(AutomationProperties.GetAutomationId(list), "language.problems.items", StringComparison.Ordinal), token).ConfigureAwait(true);
        var problem = workbench.ProblemsView.Items.Single();
        if (!problem.Detail.Contains("2:5", StringComparison.Ordinal) || !problem.Detail.Contains("B101", StringComparison.Ordinal))
            throw new InvalidOperationException("The Problems pane did not contain the expected source diagnostic.");
        rows.SetCurrentValue(ListBox.SelectedItemProperty, problem);
        await ClickAsync(window, "language.problem.open.toolbar", token).ConfigureAwait(true);
        await WaitAsync(() => ReferenceEquals(source, workbench.Layout.CurrentSource), "return to the same source view", token)
            .ConfigureAwait(true);
    }

    private static async Task EditAndSaveOpcodeAsync(WorkbenchWindow window, DocumentViewModel source,
        TextEditor editor, int previousLength, string opcode, CancellationToken token)
    {
        editor.Select(editor.Document.GetLineByNumber(2).Offset + 4, previousLength);
        if (!editor.TextArea.Focus())
            throw new InvalidOperationException("The fixture could not focus the source editor.");
        await SendAsync(window, [new RemoteInputEvent { Kind = RemoteInputKind.Text, Text = opcode }]).ConfigureAwait(true);
        await WaitAsync(() => source.IsDirty, "edit the instruction in the source buffer", token).ConfigureAwait(true);
        await ClickAsync(window, "document.save.toolbar", token).ConfigureAwait(true);
        await WaitAsync(() => !source.IsDirty, "save the fixture source", token).ConfigureAwait(true);
    }
}
