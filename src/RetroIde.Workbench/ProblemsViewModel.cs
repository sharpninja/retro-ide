using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RetroIde.Application;
using RetroIde.Application.LanguageServers;
using RetroIde.Application.Workspaces;

namespace RetroIde.Workbench;

internal sealed partial class ProblemsViewModel(WorkbenchViewModel workbench, FeatureRegistry registry) : LanguageToolViewModel(workbench)
{
    internal const string PaneId = "problems";

    [ObservableProperty]
    public partial IReadOnlyList<ProblemRow> Items { get; private set; } = [];

    [ObservableProperty]
    public partial bool Truncated { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenProblemCommand))]
    public partial ProblemRow? SelectedProblem { get; set; }

    private LanguageProblemSnapshot _snapshot = new([], false);
    private readonly Dictionary<Guid, ProjectBuildDiagnostic[]> _buildDiagnostics = [];
    private WorkspaceExplorer.Root[] _roots = [];

    internal void Update(LanguageProblemSnapshot snapshot, WorkspaceExplorer.Root[] roots)
    {
        if (snapshot.Truncated == _snapshot.Truncated && snapshot.Items.SequenceEqual(_snapshot.Items) && roots.SequenceEqual(_roots))
            return;

        foreach (var removed in _buildDiagnostics.Keys.Where(id => !roots.Any(root => root.Id == id)).ToArray())
            _buildDiagnostics.Remove(removed);
        _snapshot = snapshot;
        _roots = roots;
        RefreshLabels();
    }

    internal void UpdateBuild(ProjectBuild.Result result)
    {
        if (result.Diagnostics.Length == 0)
            _buildDiagnostics.Remove(result.RootId);
        else
            _buildDiagnostics[result.RootId] = result.Diagnostics;
        RefreshLabels();
    }

    internal void RefreshLabels()
    {
        var selected = SelectedProblem;
        Items = [.. _snapshot.Items.Select(CreateLanguageRow), .. CreateBuildRows()];
        Truncated = _snapshot.Truncated;
        SelectedProblem = Items.FirstOrDefault(row => SameProblem(row, selected));
    }

    private ProblemRow CreateLanguageRow(LanguageProblem item)
    {
        var range = item.Location.Range.Start;
        var location = FormatLocation(item.Document.RootId, item.Document.RelativePath, (long)range.Line + 1, (long)range.Character + 1);
        var severity = Localization.Text(WorkbenchText.LanguageSeverity(item.Severity));
        var origin = Localization.Text(WorkbenchText.LanguageProblemSource);
        return new LanguageRow(item, $"{severity} · {item.Message}", $"{location} · {origin}{DescribeSource(item)}");
    }

    private IEnumerable<ProblemRow> CreateBuildRows()
    {
        var origin = Localization.Text(WorkbenchText.BuildProblemSource);
        foreach (var root in _roots)
        {
            if (!_buildDiagnostics.TryGetValue(root.Id, out var diagnostics))
                continue;
            foreach (var item in diagnostics)
            {
                var location = FormatLocation(root.Id, item.RelativePath, item.Position.Line, item.Position.Column);
                var severityId = string.Equals(item.Severity, "error", StringComparison.Ordinal) ? 1 : 2;
                var severity = Localization.Text(WorkbenchText.LanguageSeverity(severityId));
                var source = item.Code is { } code ? $"{origin} {code}" : origin;
                yield return new BuildRow(root.Id, item, $"{severity} · {item.Message}", $"{location} · {source}");
            }
        }
    }

    private string FormatLocation(Guid rootId, string relativePath, long line, long column)
    {
        var file = _roots.Length > 1 && _roots.FirstOrDefault(root => root.Id == rootId) is { } root
            ? Path.Combine(root.Path, relativePath).Replace('\\', '/') : relativePath;
        return string.Create(CultureInfo.InvariantCulture, $"{file} · {line}:{column}");
    }

    private static bool SameProblem(ProblemRow row, ProblemRow? selected) => (row, selected) switch
    {
        (LanguageRow left, LanguageRow right) => left.Problem == right.Problem,
        (BuildRow left, BuildRow right) => left.RootId == right.RootId && left.Diagnostic == right.Diagnostic,
        _ => false,
    };

    private static string DescribeSource(LanguageProblem item) => string.IsNullOrWhiteSpace(item.Source)
        ? "" : string.IsNullOrWhiteSpace(item.Code) ? $" · {item.Source}" : $" · {item.Source} {item.Code}";

    [RelayCommand]
    private Task OpenPaneAsync(CancellationToken token) => SendAsync(registry.FocusTool, new FocusToolInput(PaneId), token);

    private bool CanOpenProblem() => SelectedProblem is not null;

    [RelayCommand(CanExecute = nameof(CanOpenProblem))]
    private Task OpenProblemAsync(CancellationToken token) => SelectedProblem switch
    {
        LanguageRow { Problem: var item } => SendAsync(registry.Language.OpenLocation,
            new LanguageServerFeatures.OpenLocationInput(item.Document, item.SessionId, item.Location), token),
        BuildRow build => SendAsync(registry.Explorer.OpenEntry,
            new ExplorerFeatures.OpenEntryInput(build.RootId, build.Diagnostic.RelativePath, build.Diagnostic.Position), token),
        _ => Task.CompletedTask,
    };

    internal abstract record ProblemRow(string Title, string Detail)
    {
        public sealed override string ToString() => Title;
    }

    private sealed record LanguageRow(LanguageProblem Problem, string Title, string Detail) : ProblemRow(Title, Detail);
    private sealed record BuildRow(Guid RootId, ProjectBuildDiagnostic Diagnostic, string Title, string Detail) : ProblemRow(Title, Detail);
}
