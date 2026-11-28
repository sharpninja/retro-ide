using RetroIde.Application;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;

namespace RetroIde.Workbench;

public sealed partial class WorkbenchController
{
    private readonly Dictionary<SessionIdentity, DebugSession> _debugSessions = [];
    private Task _debugSessionDrain = Task.CompletedTask;
    private SessionIdentity? _displayedDebugSession;

    internal Task DrainDebugSessionsAsync()
    {
        RetireDebugSessions(owner: null);
        return _debugSessionDrain;
    }

    private void RetireDebugSessions(Guid? owner)
    {
        var sessions = _debugSessions.Where(pair => owner is null || pair.Value.Owner == owner).ToArray();
        if (sessions.Length == 0)
            return;

        foreach (var session in sessions)
            _debugSessions.Remove(session.Key);
        if (_displayedDebugSession is { } displayed && !_debugSessions.ContainsKey(displayed))
            RestoreDebugPresentation(identity: null);
        _debugSessionDrain = Task.WhenAll(_debugSessionDrain, Task.WhenAll(sessions.Select(item => CloseDebugSessionAsync(item.Value.Session))));
    }

    private static async Task CloseDebugSessionAsync(PinnedEmulatorSession session)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.CloseAndReleaseAsync(Guid.NewGuid(), "workbench", deadline.Token).ConfigureAwait(false);
    }

    private void RestoreDebugPresentation(SessionIdentity? identity)
    {
        var restored = identity is { } key && _debugSessions.TryGetValue(key, out var session) ? session : null;
        _displayedDebugSession = restored is null ? null : identity;
        try { _layout.PresentEmulationSession(restored?.Description); }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(_logger, error, "restore emulation session presentation");
        }
    }

    private sealed record DebugSession(Guid Owner, PinnedEmulatorSession Session, string Description);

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

        public bool IsCurrentProject(WorkspaceExplorer.Root project, WorkbenchAddress address) =>
            ReferenceEquals(Controller.Resolve(View.ViewKey), this) && View.Address == address && Explorer.FindProject(project.Id) == project;

        public bool TryAdoptSession(ProjectLaunchPreset preset, PinnedEmulatorSession session)
        {
            var identity = session.InitialState.Identity;
            var connected = Controller._localization.Text(WorkbenchText.EmulationConnected);
            var description = $"{preset.Label} · {preset.MachineId} · {identity.InstanceId:D} · {connected}";
            if (!Controller._debugSessions.TryAdd(identity, new DebugSession(View.ViewKey, session, description)))
                return false;

            var previous = Controller._displayedDebugSession;
            try
            {
                Controller._displayedDebugSession = identity;
                Controller._layout.PresentEmulationSession(description);
                Controller._layout.SelectDocument("emulation");
                return Controller._debugSessions.ContainsKey(identity);
            }
            catch
            {
                Controller._debugSessions.Remove(identity);
                Controller.RestoreDebugPresentation(previous);
                throw;
            }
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
