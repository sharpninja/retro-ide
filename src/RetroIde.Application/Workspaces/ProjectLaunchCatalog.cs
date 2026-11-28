using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RetroIde.Application.Emulators;

namespace RetroIde.Application.Workspaces;

internal static class ProjectLaunchCatalog
{
    private const string ResourcePrefix = "RetroIde.Profiles.";
    private const int MaximumProjectPresets = 128;
    private const string LaunchFileName = "launch.json";

    internal sealed record Choice(string Id, string Label, string MachineId, string AdapterId, string BucketId, string BundleId);
    internal sealed record Snapshot(Choice[] Presets,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] Choice? ActivePreset,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ActiveRevision);
    internal sealed record Active(ProjectLaunchPreset Preset, string Revision);

    internal static Active? CaptureActive(string project)
    {
        try
        {
            return ReadActive(Path.Combine(project, ".retroide")) is { Preset: { } preset, Revision: var revision }
                ? new Active(preset, revision) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // A missing, malformed or unavailable preset cannot authorize a launch.
            return null;
        }
    }

    internal static Snapshot Read(string project, CancellationToken token)
    {
        var directory = Path.Combine(project, ".retroide");
        return Describe(ReadChoices(directory, token), ReadActive(directory));
    }

    internal static async Task<Snapshot> SelectAsync(string project, string stateRoot, string presetId, string? expectedRevision,
        CancellationToken token)
    {
        using var access = await BundleFileLock.OpenProjectAsync(stateRoot, project, token).ConfigureAwait(false);
        if (!Directory.Exists(project))
            throw new DirectoryNotFoundException("The selected project folder no longer exists.");

        var directory = Path.Combine(project, ".retroide");
        var choices = ReadChoices(directory, token);
        if (string.IsNullOrWhiteSpace(presetId) || !choices.TryGetValue(presetId, out var selected))
            throw new EmulatorWorkspace.Rejected("emulator_preset_missing", "The selected launch preset is unavailable.");

        var current = ReadActive(directory);
        RequireRevision(current, expectedRevision);
        if (!string.Equals(current?.Revision, selected.Revision, StringComparison.Ordinal))
        {
            if (!EmulatorProjectSelectionStore.ExistsAs(directory, directoryExpected: true))
                Directory.CreateDirectory(directory);
            Write(directory, selected.Bytes, expectedRevision, token);
        }
        return Describe(choices, selected);
    }

    private static SortedDictionary<string, PresetFile> ReadChoices(string directory, CancellationToken token)
    {
        var choices = new SortedDictionary<string, PresetFile>(StringComparer.Ordinal);
        var assembly = typeof(ProjectLaunchCatalog).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(static name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            token.ThrowIfCancellationRequested();
            using var source = assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException($"Launch preset resource {name} is missing.");
            AddChoice(choices, ReadFile(source), name);
        }

        if (!EmulatorProjectSelectionStore.ExistsAs(directory, directoryExpected: true))
            return choices;
        var custom = Path.Combine(directory, "presets");
        if (!EmulatorProjectSelectionStore.ExistsAs(custom, directoryExpected: true))
            return choices;

        var files = Directory.EnumerateFiles(custom, "*.json").Take(MaximumProjectPresets + 1).ToArray();
        if (files.Length > MaximumProjectPresets)
            throw new InvalidDataException("The project has too many launch preset files.");
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            if (EmulatorProjectSelectionStore.ExistsAs(path, directoryExpected: false))
            {
                using var source = OpenRead(path);
                AddChoice(choices, ReadFile(source), Path.GetFileName(path));
            }
        }
        return choices;
    }

    private static void AddChoice(SortedDictionary<string, PresetFile> choices, PresetFile file, string name)
    {
        if (file.Preset is not { } preset)
            throw new InvalidDataException($"Launch preset {name} is malformed.");
        if (!choices.TryAdd(preset.Id, file))
            throw new InvalidDataException($"Launch preset ID {preset.Id} is declared twice.");
    }

    private static PresetFile? ReadActive(string directory)
    {
        var path = Path.Combine(directory, LaunchFileName);
        if (!EmulatorProjectSelectionStore.ExistsAs(directory, directoryExpected: true) ||
            !EmulatorProjectSelectionStore.ExistsAs(path, directoryExpected: false))
            return null;
        try
        {
            using var source = OpenRead(path);
            return ReadFile(source);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static PresetFile ReadFile(Stream source)
    {
        if (source.Length > ProjectConfiguration.MaximumConfigurationBytes)
            throw new InvalidDataException("The launch preset exceeds its permitted size.");
        var bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1)
            throw new InvalidDataException("The launch preset changed while it was being read.");
        ProjectLaunchPreset? preset;
        try
        {
            var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            using var document = JsonDocument.Parse(bytes.AsMemory(offset));
            preset = ProjectLaunchPreset.Parse(document.RootElement);
        }
        catch (JsonException) { preset = null; }
        return new(preset, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static void Write(string directory, byte[] bytes, string? expectedRevision, CancellationToken token)
    {
        var path = Path.Combine(directory, LaunchFileName);
        var pending = Path.Combine(directory, $".launch-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            RequireRevision(ReadActive(directory), expectedRevision);
            File.Move(pending, path, overwrite: expectedRevision is not null);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static void RequireRevision(PresetFile? current, string? expectedRevision)
    {
        if (!string.Equals(current?.Revision, expectedRevision, StringComparison.Ordinal))
            throw new EmulatorWorkspace.Rejected("revision_conflict", "The launch preset changed. Reload the project presets before selecting one.");
    }

    private static Snapshot Describe(SortedDictionary<string, PresetFile> choices, PresetFile? active) => new(
        choices.Values.Select(static file => Describe(file.Preset!)).ToArray(),
        active?.Preset is { } preset ? Describe(preset) : null, active?.Revision);

    private static Choice Describe(ProjectLaunchPreset preset) => new(preset.Id, preset.Label, preset.MachineId, preset.AdapterId,
        preset.BucketId, preset.BundleId);

    private sealed record PresetFile(ProjectLaunchPreset? Preset, byte[] Bytes, string Revision);
}
