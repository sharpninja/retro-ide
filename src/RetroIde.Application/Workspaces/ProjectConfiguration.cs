using System.Text.Json;

namespace RetroIde.Application.Workspaces;

internal static class ProjectConfiguration
{
    internal const int MaximumConfigurationBytes = 64 * 1024;

    internal static async Task<JsonDocument?> ReadAsync(string directory, string relativePath, CancellationToken token)
    {
        var path = Path.Combine(directory, relativePath);
        if (!File.Exists(path) || WorkspaceExplorer.TraversesLink(directory, relativePath))
            return null;

        try
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return source.Length <= MaximumConfigurationBytes
                ? await JsonDocument.ParseAsync(source, cancellationToken: token).ConfigureAwait(false)
                : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    internal static bool IsVersionOne(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var version) &&
        version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) && number == 1;

    internal static string? ReadText(JsonElement value, string property) =>
        value.TryGetProperty(property, out var text) && text.ValueKind == JsonValueKind.String &&
        text.GetString() is { } result && !string.IsNullOrWhiteSpace(result) && !result.Contains('\0') ? result : null;

    internal static string[]? ReadArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Array)
            return null;

        var values = new List<string>();
        foreach (var argument in arguments.EnumerateArray())
        {
            if (argument.ValueKind != JsonValueKind.String || argument.GetString() is not { } value || value.Contains('\0'))
                return null;
            values.Add(value);
        }
        return [.. values];
    }
}
