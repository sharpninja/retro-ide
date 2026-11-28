using RetroIde.Application.Workspaces;

namespace RetroIde.Application.Emulators;

internal sealed partial class EmulatorFeatures
{
    internal sealed record ListPresetsInput(Guid RootId);
    internal sealed record PresetInput(Guid RootId, string PresetId, string? ExpectedRevision);

    internal Feature<ListPresetsInput> ListPresets { get; } = new("emulator.project.presets", "emulator_list_launch_presets",
        "List shipped and project-defined launch presets, including the current project's active launch configuration revision.",
        static (input, view, token) => view is not IEmulatorRegistration { Emulators: { } workspace } ? Task.FromResult(Unavailable()) :
            ResolveProject(view, input.RootId) is { } project
                ? RunAsync(workspace, (_, ct) => Task.Run(() => ProjectLaunchCatalog.Read(project.Path, ct), ct), "Project launch presets read.", token, "preset")
                : Task.FromResult(MissingProject()), typeof(ProjectLaunchCatalog.Snapshot));

    internal Feature<PresetInput> UsePreset { get; } = new("emulator.project.preset.use", "emulator_use_launch_preset",
        "Set a project's launch configuration to an offered preset. Supply the current configuration revision, or null for a new configuration.",
        static (input, view, _) => ResolveProject(view, input.RootId) is { } project
            ? Prepare(view, (workspace, token) => workspace.SelectPresetAsync(project, input.PresetId, input.ExpectedRevision, token),
                "Project launch preset selected.", "preset", project)
            : Task.FromResult(MissingProject()), typeof(ProjectLaunchCatalog.Snapshot), mutation: true);
}
