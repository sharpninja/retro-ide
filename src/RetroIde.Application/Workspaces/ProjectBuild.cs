using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RetroIde.Application.Workspaces;

internal sealed record ProjectBuild(string Executable, IReadOnlyList<string> Arguments)
{
    private const string ConfigurationPath = ".retroide/build.json";
    private const int MaximumConfigurationBytes = 64 * 1024;
    private const int MaximumOutputCharacters = 64 * 1024;

    internal sealed record Result(Guid RootId, int ExitCode, string Output, string ErrorOutput,
        ProjectBuildDiagnostic[] Diagnostics);

    internal static async Task<ProjectBuild?> ReadAsync(string directory, CancellationToken token)
    {
        var path = Path.Combine(directory, ConfigurationPath);
        if (!File.Exists(path) || WorkspaceExplorer.TraversesLink(directory, ConfigurationPath))
            return null;

        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length > MaximumConfigurationBytes)
            return null;
        using var document = await JsonDocument.ParseAsync(source, cancellationToken: token).ConfigureAwait(false);
        return ReadDefinition(document.RootElement);
    }

    private static ProjectBuild? ReadDefinition(JsonElement definition)
    {
        if (definition.ValueKind != JsonValueKind.Object ||
            !definition.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number != 1 ||
            !definition.TryGetProperty("executable", out var executable) || executable.ValueKind != JsonValueKind.String ||
            executable.GetString() is not { } program || string.IsNullOrWhiteSpace(program) || program.Contains('\0') ||
            !definition.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Array)
            return null;

        var values = new List<string>();
        foreach (var argument in arguments.EnumerateArray())
        {
            if (argument.ValueKind != JsonValueKind.String || argument.GetString() is not { } value || value.Contains('\0'))
                return null;
            values.Add(value);
        }
        return new ProjectBuild(program, values);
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
