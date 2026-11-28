using System.Diagnostics;
using System.Text;

namespace RetroIde.Application.Workspaces;

internal sealed record ProjectBuild(string Executable, IReadOnlyList<string> Arguments)
{
    private const string ConfigurationPath = ".retroide/build.json";
    private const int MaximumOutputCharacters = 64 * 1024;

    internal sealed record Result(Guid RootId, int ExitCode, string Output, string ErrorOutput,
        ProjectBuildDiagnostic[] Diagnostics);

    internal static async Task<ProjectBuild?> ReadAsync(string directory, CancellationToken token)
    {
        using var document = await ProjectConfiguration.ReadAsync(directory, ConfigurationPath, token).ConfigureAwait(false);
        if (document is null || !ProjectConfiguration.IsVersionOne(document.RootElement))
            return null;

        var definition = document.RootElement;
        return ProjectConfiguration.ReadText(definition, "executable") is { } executable &&
            definition.TryGetProperty("arguments", out var arguments) &&
            ProjectConfiguration.ReadArguments(arguments) is { } values ? new ProjectBuild(executable, values) : null;
    }

    internal async Task<Result> ExecuteAsync(WorkspaceExplorer.Root project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var program = Executable.Contains('/') ? Path.GetFullPath(Executable, project.Path) : Executable;
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = project.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in Arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The project build did not start.");
        process.StandardInput.Close();
        var output = ReadOutputAsync(process.StandardOutput, token);
        var error = ReadOutputAsync(process.StandardError, token);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            var streams = await Task.WhenAll(output, error).ConfigureAwait(false);
            var diagnostics = ProjectBuildDiagnostic.Read(project.Path, streams[0], streams[1]);
            return new Result(project.Id, process.ExitCode, streams[0], streams[1], diagnostics);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            try { await Task.WhenAll(output, error).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            throw;
        }
    }

    private static async Task<string> ReadOutputAsync(TextReader stream, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        while (await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is > 0 and var count)
        {
            var available = Math.Min(count, MaximumOutputCharacters - text.Length);
            text.Append(buffer, 0, available);
            truncated |= available < count;
        }
        if (truncated)
            text.Append("\n[Build output truncated.]");
        return text.ToString();
    }
}
