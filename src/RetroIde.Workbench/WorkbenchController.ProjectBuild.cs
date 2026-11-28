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
    private WorkspaceExplorer.Root? _projectCommandRoot;
    private ProjectBuildFeatures.CommandAvailability _projectAvailability;
    private CancellationTokenSource? _projectCommandProbe;
    private Task _projectCommandReads = Task.CompletedTask;
    private bool _projectCommandReadsStopped;

    internal Task DrainDebugSessionsAsync()
    {
        RetireDebugSessions(owner: null);
        return _debugSessionDrain;
    }

    internal Task DrainProjectCommandReadsAsync()
    {
        _projectCommandReadsStopped = true;
        _projectCommandProbe?.Cancel();
        return _projectCommandReads;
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
        var state = session.PresentedState;
        var status = state.Lifecycle != SessionLifecycle.Connected ? WorkbenchText.EmulationLifecycle(state.Lifecycle) : session.ObservationErrorCode switch
        {
            AdapterErrorCodes.EventStreamUnavailable => WorkbenchText.EmulationEventStreamUnavailable,
            AdapterErrorCodes.Disconnected => WorkbenchText.EmulationDisconnected,
            not null => WorkbenchText.EmulationStatusUnavailable,
            _ => WorkbenchText.EmulationLifecycle(state.Lifecycle),
        };
        var description = $"{session.Label} · {session.MachineId} · {state.Identity.InstanceId:D} · {_localization.Text(status)}";
        if (state.Lifecycle == SessionLifecycle.Connected && session.ObservationErrorCode is null && state.Execution != ExecutionStatus.Unknown)
            description += $" · {_localization.Text(WorkbenchText.EmulationExecution(state.Execution))}";
        else if (state.Lifecycle == SessionLifecycle.Faulted && !string.IsNullOrWhiteSpace(state.FaultDiagnostic))
            description += $" · {state.FaultDiagnostic}";
        _layout.PresentEmulationSession(description);
    }

    private async Task ObserveDebugSessionAsync(SessionIdentity identity, DebugSession watched)
    {
        try
        {
            await foreach (var result in watched.Session.Control.WatchAsync(watched.Session.InitialState.Cursor, CancellationToken.None).ConfigureAwait(false))
            {
                if (result.Value is SessionEventStreamStatus stream)
                    QueueDebugObservation(identity, watched, stream.Available ? null : AdapterErrorCodes.EventStreamUnavailable);
                else if (!result.Succeeded || result.Value is SessionStateChanged)
                    QueueDebugObservation(identity, watched, result.Error?.Code, stateReported: result.Value is SessionStateChanged);
            }
        }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(_logger, error, "observe emulation session lifecycle");
            QueueDebugObservation(identity, watched, AdapterErrorCodes.Unavailable);
        }
    }

    private void QueueDebugObservation(SessionIdentity identity, DebugSession watched, string? errorCode, bool stateReported = false)
    {
        var state = watched.Session.Control.State;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !_debugSessions.TryGetValue(identity, out var current) || !ReferenceEquals(watched, current))
                return;
            current.PresentedState = state;
            var stillDegraded = stateReported && current.Connected &&
                string.Equals(current.ObservationErrorCode, AdapterErrorCodes.EventStreamUnavailable, StringComparison.Ordinal);
            if (!stillDegraded)
                current.ObservationErrorCode = state.Lifecycle != SessionLifecycle.Connected &&
                    string.Equals(errorCode, AdapterErrorCodes.EventStreamUnavailable, StringComparison.Ordinal) ? null : errorCode;
            if (_displayedDebugSession == identity)
                RestoreDebugPresentation(identity);
            PublishProjectCommands();
        }, DispatcherPriority.Background);
    }

    private sealed class DebugSession(Guid owner, Guid projectId, PinnedEmulatorSession session, ProjectLaunchCatalog.Active target)
    {
        internal Guid Owner { get; } = owner;
        internal Guid ProjectId { get; } = projectId;
        internal PinnedEmulatorSession Session { get; } = session;
        internal string Label => target.Preset.Label;
        internal string MachineId => target.Preset.MachineId;
        internal string TargetRevision => target.Revision;
        internal SessionState PresentedState { get; set; } = session.InitialState;
        internal string? ObservationErrorCode { get; set; }
        internal bool Connected => PresentedState.Lifecycle == SessionLifecycle.Connected &&
            !string.Equals(ObservationErrorCode, AdapterErrorCodes.Disconnected, StringComparison.Ordinal);
    }

    private WorkspaceExplorer.Root? FindCommandProject()
    {
        if (_views.Count == 0)
            return null;
        if (_explorerSelection is { } selection)
            return _workspaceExplorer.FindProject(selection.RootId);
        var projects = _workspaceExplorer.Roots.Where(root => root.Kind == WorkspaceExplorer.RootKind.Project).Take(2).ToArray();
        return projects.Length == 1 ? projects[0] : null;
    }

    private void RefreshBuildProject(bool invalidate = false)
    {
        if (_disposed || _projectCommandReadsStopped)
            return;
        var project = FindCommandProject();
        if (invalidate || project != _projectCommandRoot)
        {
            _projectCommandProbe?.Cancel();
            _projectCommandProbe = null;
            _projectCommandRoot = project;
            _projectAvailability = default;
            if (project is not null)
            {
                var probe = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                _projectCommandProbe = probe;
                _projectCommandReads = CombineDrains(_projectCommandReads, ReadProjectCommandsAsync(project, probe));
            }
        }
        PublishProjectCommands();
    }

    private async Task ReadProjectCommandsAsync(WorkspaceExplorer.Root project, CancellationTokenSource probe)
    {
        try
        {
            var token = probe.Token;
            var availability = await Task.Run(() => ProjectBuildFeatures.ReadAvailabilityAsync(project, Emulators, token), token).ConfigureAwait(true);
            if (!token.IsCancellationRequested && ReferenceEquals(_projectCommandProbe, probe) && !_disposed)
            {
                _projectAvailability = availability;
                PublishProjectCommands();
            }
        }
        catch (OperationCanceledException) when (probe.IsCancellationRequested) { }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(_logger, error, "read Project command availability");
        }
        finally
        {
            if (ReferenceEquals(_projectCommandProbe, probe))
                _projectCommandProbe = null;
            probe.Dispose();
        }
    }

    private void PublishProjectCommands()
    {
        var project = _projectCommandRoot?.Id;
        var enabled = !_interaction.IsBlocked(ProjectBuildFeatures.BuildId);
        var target = _projectAvailability.Target;
        foreach (var registration in _views.Values.ToArray())
        {
            var attach = target?.Preset.Plan.Connection is EmulatorConnection.Attach;
            var alreadyAttached = project is { } id && target is not null && registration.IsTargetAttached(id, target);
            registration.View.SetBuildProject(project, enabled && _projectAvailability.Build,
                enabled && _projectAvailability.Build && target is not null && !alreadyAttached,
                enabled && attach && !alreadyAttached);
        }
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

        public bool IsTargetAttached(Guid projectId, ProjectLaunchCatalog.Active target) =>
            target.Preset.Plan.Connection is EmulatorConnection.Attach && Controller._debugSessions.Values.Any(session =>
                session.Owner == View.ViewKey && session.ProjectId == projectId && session.Connected &&
                string.Equals(session.TargetRevision, target.Revision, StringComparison.Ordinal));

        public ProjectBuildFeatures.DebugSessionState[] ReadDebugSessions(Guid projectId) =>
            Controller._debugSessions.Where(pair => pair.Value.Owner == View.ViewKey && pair.Value.ProjectId == projectId)
                .Select(pair => new ProjectBuildFeatures.DebugSessionState(pair.Value.PresentedState,
                    pair.Key == Controller._displayedDebugSession, pair.Value.ObservationErrorCode)).ToArray();

        public bool TryAdoptSession(Guid projectId, ProjectLaunchCatalog.Active target, PinnedEmulatorSession session)
        {
            var identity = session.InitialState.Identity;
            var tracked = new DebugSession(View.ViewKey, projectId, session, target);
            if (Controller._debugSessions.TryGetValue(identity, out var retired) &&
                (retired.Owner != View.ViewKey || retired.ProjectId != projectId || retired.Connected ||
                retired.Session.InitialState.ClosePolicy != SessionClosePolicy.Detach ||
                target.Preset.Plan.Connection is not EmulatorConnection.Attach))
                    return false;
            Controller._debugSessions[identity] = tracked;

            var previous = Controller._displayedDebugSession;
            try
            {
                Controller._displayedDebugSession = identity;
                Controller.PresentDebugSession(tracked);
                Controller._layout.SelectDocument("emulation");
                _ = Controller.ObserveDebugSessionAsync(identity, tracked);
                Controller.PublishProjectCommands();
                if (retired is not null)
                    Controller._debugSessionDrain = Task.WhenAll(Controller._debugSessionDrain, retired.Session.DisposeAsync().AsTask());
                return Controller._debugSessions.ContainsKey(identity);
            }
            catch
            {
                if (retired is null)
                    Controller._debugSessions.Remove(identity);
                else
                    Controller._debugSessions[identity] = retired;
                Controller.RestoreDebugPresentation(previous);
                Controller.PublishProjectCommands();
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
