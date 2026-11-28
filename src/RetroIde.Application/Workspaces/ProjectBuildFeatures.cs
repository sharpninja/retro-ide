using System.Text.Json;
using RetroIde.Application.Emulators;

namespace RetroIde.Application.Workspaces;

internal sealed partial class ProjectBuildFeatures
{
    internal const string BuildId = "project.build";

    internal sealed record ProjectInput(Guid RootId);
    internal readonly record struct CommandAvailability(bool Build, ProjectLaunchCatalog.Active? Target);

    internal interface IRegistration
    {
        void SetBuildBusy(bool busy);
        void PublishBuild(WorkspaceExplorer.Root project, ProjectBuild.Result result);
        bool IsCurrentProject(WorkspaceExplorer.Root project, WorkbenchAddress address);
        bool IsTargetAttached(Guid projectId, ProjectLaunchCatalog.Active target);
        bool TryAdoptSession(Guid projectId, ProjectLaunchCatalog.Active target, PinnedEmulatorSession session);
        DebugSessionState[] ReadDebugSessions(Guid projectId);
    }

    internal static async Task<CommandAvailability> ReadAvailabilityAsync(WorkspaceExplorer.Root project, EmulatorWorkspace? workspace,
        CancellationToken token)
    {
        var build = await ProjectBuild.ReadAsync(project.Path, token).ConfigureAwait(false) is not null;
        if (workspace is null || ProjectLaunchCatalog.CaptureActive(project.Path) is not { } active ||
            workspace.ReadPresetPin(project, active.Preset) is not { } pin)
            return new(build, null);

        var failure = await workspace.VerifyPresetAsync(pin, active.Preset, token).ConfigureAwait(false);
        return new(build, failure is null ? active : null);
    }

    internal Feature<ProjectInput> Build { get; } = new(BuildId, "project_build",
        "Build the registered project using its local build configuration.", PrepareAsync,
        typeof(ProjectBuild.Result), mutation: true, background: true);

    private static async Task<FeatureOutcome> PrepareAsync(ProjectInput input, IWorkbenchRegistration view, CancellationToken token)
    {
        if (FindProject(view, input.RootId) is not { } project)
            return MissingProject();

        var definition = await ProjectBuild.ReadAsync(project.Path, token).ConfigureAwait(false);
        if (definition is null)
            return new("project_build_configuration", "Add a supported .retroide/build.json to build the project.");

        return new FeatureOutcome("ok", "Project build prepared.")
        {
            Commit = current => FindProject(current, input.RootId) == project
                ? new FeatureOutcome("ok", "Project build authorized.")
                {
                    ExecuteAuthorizedAsync = cancellationToken => BuildAsync(project, definition, current as IRegistration, cancellationToken),
                }
                : MissingProject(),
        };
    }

    private static async Task<FeatureOutcome> BuildAsync(WorkspaceExplorer.Root project, ProjectBuild definition,
        IRegistration? projection, CancellationToken token)
    {
        projection?.SetBuildBusy(true);
        try
        {
            var result = await definition.ExecuteAsync(project, token).ConfigureAwait(true);
            projection?.PublishBuild(project, result);
            return result.ExitCode == 0
                ? FeatureOutcome.Success("Project build succeeded.", result)
                : new FeatureOutcome("project_build_failed", "The configured build exited with an error.",
                    JsonSerializer.SerializeToElement(result, WireJson.Options));
        }
        finally { projection?.SetBuildBusy(false); }
    }

    private static WorkspaceExplorer.Root? FindProject(IWorkbenchRegistration view, Guid id) =>
        view is IExplorerRegistration { HasExplorer: true } explorer ? explorer.Explorer.FindProject(id) : null;

    private static FeatureOutcome MissingProject() =>
        new("project_not_open", "Open the selected root as a project in this workbench.");
}
