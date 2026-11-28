using System.Text.Json;
using RetroIde.Application.Emulators;
using RetroIde.Emulation;

namespace RetroIde.Application.Workspaces;

internal sealed record ProjectLaunchPreset(string Id, string Label, string MachineId, string AdapterId, string BucketId,
    string BundleId, EmulatorSessionPlan Plan)
{
    internal static async Task<ProjectLaunchPreset?> ReadAsync(string directory, CancellationToken token)
    {
        using var document = await ProjectConfiguration.ReadAsync(directory, ".retroide/launch.json", token).ConfigureAwait(false);
        return document is null ? null : Parse(document.RootElement);
    }

    internal static ProjectLaunchPreset? Parse(JsonElement root)
    {
        if (!ProjectConfiguration.IsVersionOne(root) ||
            ProjectConfiguration.ReadText(root, "id") is not { } id ||
            ProjectConfiguration.ReadText(root, "label") is not { } label ||
            !ReadObject(root, "machine", out var machine) ||
            ProjectConfiguration.ReadText(machine, "id") is not { } machineId ||
            !ReadObject(root, "connection", out var connection) ||
            ProjectConfiguration.ReadText(connection, "adapter") is not { } adapter ||
            !ReadObject(connection, "bundle", out var bundle) ||
            ProjectConfiguration.ReadText(bundle, "bucket") is not { } bucketId ||
            ProjectConfiguration.ReadText(bundle, "id") is not { } bundleId ||
            ParseConnection(connection) is not { } target)
            return null;

        return new ProjectLaunchPreset(id, label, machineId, adapter, bucketId, bundleId,
            new EmulatorSessionPlan(id, target, connection.Clone()));
    }

    private static EmulatorConnection? ParseConnection(JsonElement connection)
    {
        var mode = ProjectConfiguration.ReadText(connection, "mode");
        if (string.Equals(mode, "attach", StringComparison.Ordinal))
        {
            var endpoint = ProjectConfiguration.ReadText(connection, "endpointSetting");
            return endpoint is null ? null : new EmulatorConnection.Attach(endpoint);
        }

        if (mode is not ("launch" or "adapter-owned"))
            return null;

        var values = connection.TryGetProperty("arguments", out var arguments) ? ProjectConfiguration.ReadArguments(arguments) : [];
        if (values is null)
            return null;
        var entry = ProjectConfiguration.ReadText(connection, "entryPoint") ?? "emulator";
        var policy = string.Equals(mode, "adapter-owned", StringComparison.Ordinal)
            ? SessionClosePolicy.Detach : SessionClosePolicy.StopOwnedHost;
        return new EmulatorConnection.Launch(entry, [.. values], policy);
    }

    private static bool ReadObject(JsonElement parent, string name, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
}
