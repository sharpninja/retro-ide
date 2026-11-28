using Avalonia.Threading;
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
        try { PresentDebugSession(restored); }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(_logger, error, "restore emulation session presentation");
        }
    }

    private void OnDebugLocaleChanged(object? sender, EventArgs args) => RestoreDebugPresentation(_displayedDebugSession);

    private void PresentDebugSession(DebugSession? session)
    {
        if (session is null)
        {
            _layout.PresentEmulationSession(null);
            return;
        }
        var state = session.Session.Control.State;
        var status = session.ObservationErrorCode switch
        {
            AdapterErrorCodes.Disconnected => WorkbenchText.EmulationDisconnected,
            not null => WorkbenchText.EmulationStatusUnavailable,
            _ => WorkbenchText.EmulationLifecycle(state.Lifecycle),
        };
        var description = $"{session.Label} · {session.MachineId} · {state.Identity.InstanceId:D} · {_localization.Text(status)}";
        if (state.Lifecycle == SessionLifecycle.Connected && session.ObservationErrorCode is null && state.Execution != ExecutionStatus.Unknown)
            description += $" · {_localization.Text(WorkbenchText.EmulationExecution(state.Execution))}";
        _layout.PresentEmulationSession(description);
    }

    private async Task ObserveDebugSessionAsync(SessionIdentity identity, DebugSession watched)
    {
        try
        {
            await foreach (var result in watched.Session.Control.WatchAsync(watched.Session.InitialState.Cursor, CancellationToken.None).ConfigureAwait(false))
            {
                if (!result.Succeeded || result.Value is SessionStateChanged)
                    QueueDebugObservation(identity, watched, result.Error?.Code);
            }
        }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(_logger, error, "observe emulation session lifecycle");
            QueueDebugObservation(identity, watched, AdapterErrorCodes.Unavailable);
        }
    }

    private void QueueDebugObservation(SessionIdentity identity, DebugSession watched, string? errorCode) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !_debugSessions.TryGetValue(identity, out var current) || !ReferenceEquals(watched, current))
                return;
            current.ObservationErrorCode = errorCode;
            if (_displayedDebugSession == identity)
                RestoreDebugPresentation(identity);
        }, DispatcherPriority.Background);

    private sealed class DebugSession(Guid owner, Guid projectId, PinnedEmulatorSession session, string label, string machineId)
    {
        internal Guid Owner { get; } = owner;
        internal Guid ProjectId { get; } = projectId;
        internal PinnedEmulatorSession Session { get; } = session;
        internal string Label { get; } = label;
        internal string MachineId { get; } = machineId;
        internal string? ObservationErrorCode { get; set; }
    }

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

        public ProjectBuildFeatures.DebugSessionState[] ReadDebugSessions(Guid projectId) =>
            Controller._debugSessions.Where(pair => pair.Value.Owner == View.ViewKey && pair.Value.ProjectId == projectId)
                .Select(pair => new ProjectBuildFeatures.DebugSessionState(pair.Value.Session.Control.State,
                    pair.Key == Controller._displayedDebugSession, pair.Value.ObservationErrorCode)).ToArray();

        public bool TryAdoptSession(Guid projectId, ProjectLaunchPreset preset, PinnedEmulatorSession session)
        {
            var identity = session.InitialState.Identity;
            var tracked = new DebugSession(View.ViewKey, projectId, session, preset.Label, preset.MachineId);
            if (!Controller._debugSessions.TryAdd(identity, tracked))
                return false;

            var previous = Controller._displayedDebugSession;
            try
            {
                Controller._displayedDebugSession = identity;
                Controller.PresentDebugSession(tracked);
                Controller._layout.SelectDocument("emulation");
                _ = Controller.ObserveDebugSessionAsync(identity, tracked);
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
