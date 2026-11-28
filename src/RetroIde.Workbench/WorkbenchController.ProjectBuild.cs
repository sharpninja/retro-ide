using RetroIde.Application;
using RetroIde.Application.Workspaces;

namespace RetroIde.Workbench;

public sealed partial class WorkbenchController
{
    private Guid? EligibleBuildProject()
    {
        if (_interaction.IsBlocked(ProjectBuildFeatures.BuildId))
            return null;
        if (_explorerSelection is { } selection)
            return _workspaceExplorer.FindProject(selection.RootId)?.Id;
        var projects = _workspaceExplorer.Roots.Where(root => root.Kind == WorkspaceExplorer.RootKind.Project).Take(2).ToArray();
        return projects.Length == 1 ? projects[0].Id : null;
    }

    private void RefreshBuildProject()
    {
        var project = EligibleBuildProject();
        foreach (var registration in _views.Values.ToArray())
            registration.View.SetBuildProject(project);
    }

    private sealed partial record Registration : ProjectBuildFeatures.IRegistration
    {
        public void SetBuildBusy(bool busy)
        {
            if (busy)
                Controller._interaction.Begin(ProjectBuildFeatures.BuildId);
            else
                Controller._interaction.End(ProjectBuildFeatures.BuildId);
        }

        public void PublishBuild(WorkspaceExplorer.Root project, ProjectBuild.Result result)
        {
            if (!ReferenceEquals(Controller.Resolve(View.ViewKey), this) || Explorer.FindProject(project.Id) != project)
                return;
            try { Controller._problemsView?.UpdateBuild(result); }
            catch (Exception error) when (RuntimeFailures.CanRecover(error))
            {
                RuntimeFailures.Report(Controller._logger, error, "publish project build diagnostics");
            }
        }
    }
}
