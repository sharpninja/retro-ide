using System.Globalization;
using System.Text.RegularExpressions;

namespace RetroIde.Application.Workspaces;

internal sealed partial record ProjectBuildDiagnostic(string RelativePath, SourcePosition Position, string Severity, string? Code, string Message)
{
    internal static ProjectBuildDiagnostic[] Read(string directory, string output, string error)
    {
        var diagnostics = new List<ProjectBuildDiagnostic>();
        var seen = new HashSet<ProjectBuildDiagnostic>();
        AppendDiagnostics(directory, output, diagnostics, seen);
        AppendDiagnostics(directory, error, diagnostics, seen);
        return [.. diagnostics];
    }

    private static void AppendDiagnostics(string directory, string text, List<ProjectBuildDiagnostic> diagnostics,
        HashSet<ProjectBuildDiagnostic> seen)
    {
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            if (Parse(directory, line) is { } diagnostic && seen.Add(diagnostic))
                diagnostics.Add(diagnostic);
        }
    }

    private static ProjectBuildDiagnostic? Parse(string directory, string line)
    {
        var match = CompilerDiagnostic().Match(line.Trim());
        if (!match.Success || ReadNumber(match.Groups["line"]) is not { } lineNumber ||
            RelativePathWithin(directory, match.Groups["file"].Value) is not { } relative)
            return null;

        var column = match.Groups["column"];
        var columnNumber = column.Success ? ReadNumber(column) : 1;
        if (columnNumber is null)
            return null;
        var code = match.Groups["code"];
        return new ProjectBuildDiagnostic(relative, new SourcePosition(lineNumber, columnNumber.Value),
            match.Groups["severity"].Value.ToLowerInvariant(), code.Success ? code.Value : null,
            match.Groups["message"].Value);
    }

    private static int? ReadNumber(Group group) =>
        int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number : null;

    private static string? RelativePathWithin(string directory, string original)
    {
        try
        {
            var absolute = Path.GetFullPath(original.Replace('\\', '/'), directory);
            var relative = Path.GetRelativePath(directory, absolute).Replace('\\', '/');
            return relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal) ||
                Path.IsPathRooted(relative) ? null : relative;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    [GeneratedRegex(
        @"^(?<file>.+)\((?<line>[0-9]+)(?:,(?<column>[0-9]+))?\)\s*:\s*(?<severity>error|warning)(?:\s+(?<code>[^:\s]+))?\s*:\s*(?<message>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex CompilerDiagnostic();
}
