using System.Text.Json;
using System.Text.RegularExpressions;
using RetroIde.Application.Emulators;
using RetroIde.Emulation;

namespace RetroIde.Application.Workspaces;

internal sealed partial record ProjectLaunchPreset(string Id, string Label, string MachineId, string AdapterId, string BucketId,
    string BundleId, EmulatorSessionPlan Plan)
{
    internal static async Task<ProjectLaunchPreset?> ReadAsync(string directory, CancellationToken token)
    {
        using var document = await ProjectConfiguration.ReadAsync(directory, ".retroide/launch.json", token).ConfigureAwait(false);
        return document is null ? null : Parse(document.RootElement);
    }

    internal static ProjectLaunchPreset? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetDecimal(out var number) || number != 1 ||
            ReadIdentifier(root, "id") is not { } id ||
            ProjectConfiguration.ReadText(root, "label") is not { } label ||
            !ReadObject(root, "machine", out var machine) ||
            ProjectConfiguration.ReadText(machine, "id") is not { } machineId || !ValidOptionalText(machine, "cpu") ||
            !ValidOptionalText(machine, "video") || !ValidOptionalText(machine, "profileFile") ||
            !ReadObject(root, "connection", out var connection) ||
            ReadIdentifier(connection, "adapter") is not { } adapter ||
            !ReadObject(connection, "bundle", out var bundle) ||
            ReadIdentifier(bundle, "bucket") is not { } bucketId ||
            ReadIdentifier(bundle, "id") is not { } bundleId ||
            ParseConnection(connection) is not { } target)
            return null;

        return new ProjectLaunchPreset(id, label, machineId, adapter, bucketId, bundleId,
            new EmulatorSessionPlan(id, target, connection.Clone()));
    }

    private static EmulatorConnection? ParseConnection(JsonElement connection)
    {
        var mode = ProjectConfiguration.ReadText(connection, "mode");
        var values = connection.TryGetProperty("arguments", out var arguments) ? ProjectConfiguration.ReadArguments(arguments) : [];
        if (values is null || !ValidOptionalText(connection, "entryPoint") || !ValidOptionalText(connection, "endpointSetting"))
            return null;

        if (string.Equals(mode, "attach", StringComparison.Ordinal))
        {
            var endpoint = ProjectConfiguration.ReadText(connection, "endpointSetting");
            return endpoint is null ? null : new EmulatorConnection.Attach(endpoint);
        }

        if (mode is not ("launch" or "adapter-owned"))
            return null;

        var entry = ProjectConfiguration.ReadText(connection, "entryPoint") ?? "emulator";
        var policy = string.Equals(mode, "adapter-owned", StringComparison.Ordinal)
            ? SessionClosePolicy.Detach : SessionClosePolicy.StopOwnedHost;
        return new EmulatorConnection.Launch(entry, [.. values], policy);
    }

    private static bool ReadObject(JsonElement parent, string name, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;

    private static bool ValidOptionalText(JsonElement parent, string name) =>
        !parent.TryGetProperty(name, out _) || ProjectConfiguration.ReadText(parent, name) is not null;

    private static string? ReadIdentifier(JsonElement parent, string name) =>
        ProjectConfiguration.ReadText(parent, name) is { } value && Identifier().IsMatch(value) ? value : null;

    [GeneratedRegex(@"\A[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Identifier();
}
