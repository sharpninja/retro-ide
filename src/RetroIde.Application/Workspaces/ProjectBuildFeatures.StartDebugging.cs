using System.Text.Json;
using RetroIde.Application.Emulators;
using RetroIde.Emulation;
using Pin = RetroIde.Application.Emulators.EmulatorBundleStore.Pin;

namespace RetroIde.Application.Workspaces;

internal sealed partial class ProjectBuildFeatures
{
    internal const string StartDebuggingId = "project.debug.start";
    internal const string ReattachId = "project.debug.reattach";

    internal sealed record DebugResult(ProjectBuild.Result? Build, SessionState? Session, SessionIdentity? OutstandingLaunch = null);
    internal sealed record DebugSessionState(SessionState State, bool Selected, string? ObservationErrorCode);

    internal Feature<ProjectInput> DebugSessions { get; } = new("project.debug.sessions", "project_list_emulator_sessions",
        "Read the live emulator session snapshots for the given project in this workbench.", false,
        static (input, view) => FindProject(view, input.RootId) is not null && view is IRegistration registration
            ? FeatureOutcome.Success("Emulator sessions read.", registration.ReadDebugSessions(input.RootId))
            : MissingProject(), typeof(DebugSessionState[]));

    internal Feature<ProjectInput> UnconfirmedLaunches { get; } = new("project.debug.unconfirmed-launches", "project_list_unconfirmed_emulator_launches",
        "Read unconfirmed worker shutdown records for a registered project, including launches from closed views.",
        ReadUnconfirmedLaunchesAsync, typeof(UnconfirmedLaunchStore.Receipt[]));

    internal Feature<ProjectInput> StartDebugging { get; } = new(StartDebuggingId, "project_start_debugging",
        "Build the registered project and then open its captured emulator target.", PrepareDebuggingAsync,
        typeof(DebugResult), mutation: true, background: true);

    internal Feature<ProjectInput> Reattach { get; } = new(ReattachId, "project_reattach_emulator",
        "Reconnect the registered project to its captured existing emulator instance.", PrepareReattachAsync,
        typeof(DebugResult), mutation: true, background: true);

    private static async Task<FeatureOutcome> ReadUnconfirmedLaunchesAsync(ProjectInput input, IWorkbenchRegistration view, CancellationToken token)
    {
        if (FindProject(view, input.RootId) is not { } project)
            return MissingProject();
        if (view is not IEmulatorRegistration { Emulators: { } workspace })
            return new("project_launch_unavailable", "Emulator sessions are unavailable in this workbench.");

        var receipts = await workspace.ReadUnconfirmedLaunchesAsync(project, token).ConfigureAwait(false);
        const string summary = "Unconfirmed emulator launches read.";
        return new("ok", summary)
        {
            Commit = current => FindProject(current, input.RootId) == project
                ? FeatureOutcome.Success(summary, receipts)
                : MissingProject(),
        };
    }

    private static Task<FeatureOutcome> PrepareDebuggingAsync(ProjectInput input, IWorkbenchRegistration view, ActorGrant actor,
        Guid operationId, CancellationToken token) =>
        PrepareSessionAsync(input, view, actor, operationId, requiresBuild: true, token);

    private static Task<FeatureOutcome> PrepareReattachAsync(ProjectInput input, IWorkbenchRegistration view, ActorGrant actor,
        Guid operationId, CancellationToken token) =>
        PrepareSessionAsync(input, view, actor, operationId, requiresBuild: false, token);

    private static async Task<FeatureOutcome> PrepareSessionAsync(ProjectInput input, IWorkbenchRegistration view, ActorGrant actor,
        Guid operationId, bool requiresBuild, CancellationToken token)
    {
        if (FindProject(view, input.RootId) is not { } project)
            return MissingProject();

        var address = view.Address;
        var active = await Task.Run(() => ProjectLaunchCatalog.CaptureActive(project.Path), token).ConfigureAwait(false);
        if (active is not { Preset: var preset })
            return new("project_launch_configuration", "Add a supported .retroide/launch.json for the emulator session.");
        if (!requiresBuild && preset.Plan.Connection is not EmulatorConnection.Attach)
            return new("project_reattach_configuration", "Select an attach launch configuration for the existing emulator instance.");
        if (view is not IEmulatorRegistration { Emulators: { } workspace })
            return new("project_launch_unavailable", "Emulator sessions are unavailable in this workbench.");

        var build = requiresBuild ? await ProjectBuild.ReadAsync(project.Path, token).ConfigureAwait(false) : null;
        if (requiresBuild && build is null)
            return new("project_build_configuration", "Add a supported .retroide/build.json to build the project.");

        if (workspace.ReadPresetPin(project, preset) is not { } pin || workspace.ReadSelection(project).Binding is not { Status: "ready", AdapterId: var adapter } ||
            !string.Equals(adapter, preset.AdapterId, StringComparison.Ordinal))
            return new("project_launch_binding", "Install and select the emulator bundle declared by the captured preset.");
        if (await workspace.VerifyPresetAsync(pin, preset, token).ConfigureAwait(false) is { } incompatible)
            return new(incompatible.Code, incompatible.Message);

        var captured = new CapturedLaunch(project, address, build, active, pin, workspace);
        return new FeatureOutcome("ok", "Emulator session request prepared.")
        {
            Commit = current =>
            {
                if (FindProject(current, input.RootId) != project || current is not IRegistration projection)
                    return MissingProject();
                if (projection.IsTargetAttached(project.Id, active))
                    return new("emulator_session_exists", "This emulator target already has a live connection.");
                return new("ok", "Emulator session request authorized.")
                {
                    ExecuteAuthorizedAsync = cancellationToken => BuildAndDebugAsync(captured, projection, actor, operationId, cancellationToken),
                };
            },
        };
    }

    private static async Task<FeatureOutcome> BuildAndDebugAsync(CapturedLaunch captured, IRegistration projection, ActorGrant actor,
        Guid operationId, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, actor.RevocationToken);
        projection.SetBuildBusy(true);
        try
        {
            using var launchGate = captured.Target.Preset.Plan.Connection is EmulatorConnection.Launch
                ? await captured.Workspace.LockLaunchAsync(captured.Project, linked.Token).ConfigureAwait(true) : null;
            if (launchGate is not null &&
                await captured.Workspace.ReconcileLaunchesAsync(captured.Project, captured.Target.Preset, linked.Token).ConfigureAwait(true) is { } pending)
            {
                var blocked = actor.Authorize(operationId, mutation: true, () => OperationResult.Failure(operationId,
                    AdapterErrorCodes.UnknownOutcome, "Confirm the previous emulator worker has stopped before retrying this launch."));
                return LaunchFailure(blocked.Code, blocked.Summary, build: null,
                    blocked.Code == AdapterErrorCodes.UnknownOutcome ? pending.Session : null);
            }

            if (captured.Build is null)
                return await OpenDebugSessionAsync(captured, projection, actor, operationId, built: null, linked.Token).ConfigureAwait(true);

            var built = await captured.Build.ExecuteAsync(captured.Project, linked.Token).ConfigureAwait(true);
            projection.PublishBuild(captured.Project, built);
            if (built.ExitCode != 0)
                return LaunchFailure("project_build_failed", "The configured build exited with an error.", built);

            return await OpenDebugSessionAsync(captured, projection, actor, operationId, built, linked.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (actor.RevocationToken.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return new("unauthorized", "The attachment was revoked during the debug launch.");
        }
        finally { projection.SetBuildBusy(false); }
    }

    private static async Task<FeatureOutcome> OpenDebugSessionAsync(CapturedLaunch captured, IRegistration projection, ActorGrant actor,
        Guid operationId, ProjectBuild.Result? built, CancellationToken token)
    {
        var launch = captured.Target.Preset.Plan.Connection is EmulatorConnection.Launch;
        if (launch && !await captured.Workspace.ReserveLaunchAsync(captured.Project, captured.Binding,
            captured.Target.Preset.Id, operationId, token).ConfigureAwait(true))
            return LaunchFailure(AdapterErrorCodes.Unavailable, "The launch recovery journal could not reserve this operation.", built);

        Task<AdapterResult<PinnedEmulatorSession>>? opening = null;
        try
        {
            OperationResult admitted;
            using (await captured.Workspace.LockProjectAsync(captured.Project, token).ConfigureAwait(true))
            {
                admitted = actor.Authorize(operationId, mutation: true, () =>
                {
                    if (CheckLaunch(captured, projection, operationId, token) is { } rejection)
                        return rejection;
                    opening = captured.Workspace.OpenCapturedAsync(captured.Project, captured.Binding, captured.Target.Preset.Plan, token,
                        operationId, actor.Actor);
                    return new OperationResult(operationId, "ok", "Opening the captured emulator binding.");
                });
            }
            if (opening is null)
                return LaunchFailure(admitted.Code, admitted.Summary, built);

            var result = await opening.ConfigureAwait(true);
            if (!result.Succeeded)
            {
                if (launch && result.Error.OutstandingLaunch is null && result.Error.Code != AdapterErrorCodes.UnknownOutcome)
                    await captured.Workspace.ClearLaunchReservationAsync(captured.Project, operationId).ConfigureAwait(true);
                return await ReportOpenFailureAsync(captured, actor, operationId, built, result.Error).ConfigureAwait(true);
            }

            return await PublishSessionAsync(captured, projection, actor, operationId, built, result.Value, token).ConfigureAwait(true);
        }
        finally
        {
            if (launch && opening is null)
                await captured.Workspace.ClearLaunchReservationAsync(captured.Project, operationId).ConfigureAwait(true);
        }
    }

    private static async Task<FeatureOutcome> ReportOpenFailureAsync(CapturedLaunch captured, ActorGrant actor, Guid operationId,
        ProjectBuild.Result? built, AdapterError error)
    {
        if (error.OutstandingLaunch is { } outstanding)
            await RecordUnconfirmedLaunchAsync(captured, operationId, outstanding, error.LaunchRecoveryAuthority).ConfigureAwait(true);

        var authorized = actor.Authorize(operationId, mutation: true, () => new(operationId, error.Code, error.Message));
        if (authorized.Code is "unauthorized" or "forbidden")
            return LaunchFailure(authorized.Code, authorized.Summary, built);
        return LaunchFailure(error.Code, error.Message, built, error.OutstandingLaunch);
    }

    private static Task RecordUnconfirmedLaunchAsync(CapturedLaunch captured, Guid operationId, SessionIdentity identity, string? authority) =>
        captured.Workspace.RecordUnconfirmedLaunchAsync(captured.Project, captured.Binding, captured.Target.Preset.Id, operationId, identity, authority);

    private static async Task<FeatureOutcome> PublishSessionAsync(CapturedLaunch captured, IRegistration projection, ActorGrant actor,
        Guid operationId, ProjectBuild.Result? built, PinnedEmulatorSession session, CancellationToken token)
    {
        var adopted = false;
        var duplicate = false;
        var launchStopped = true;
        OperationResult finished;
        try
        {
            using var selection = await captured.Workspace.LockProjectAsync(captured.Project, token).ConfigureAwait(true);
            finished = actor.Authorize(operationId, mutation: true, () =>
            {
                if (CheckLaunch(captured, projection, operationId, token) is { } rejection)
                    return rejection;
                adopted = projection.TryAdoptSession(captured.Project.Id, captured.Target, session);
                duplicate = !adopted;
                return adopted ? new OperationResult(operationId, "ok", built is null ? "Emulator session reattached." : "Debugger session opened.")
                    : OperationResult.Failure(operationId, "emulator_session_exists", "This emulator session is already attached.");
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            finished = actor.Authorize(operationId, mutation: true, () =>
                OperationResult.Failure(operationId, AdapterErrorCodes.Cancelled, "The debug launch was cancelled."));
        }
        finally
        {
            if (!adopted)
            {
                if (duplicate)
                    await session.DisposeAsync().ConfigureAwait(true);
                else
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    if (captured.Target.Preset.Plan.Connection is EmulatorConnection.Launch)
                    {
                        launchStopped = await session.AbortLaunchAndReleaseAsync(operationId, actor.Actor, deadline.Token).ConfigureAwait(true);
                        if (!launchStopped)
                            await RecordUnconfirmedLaunchAsync(captured, operationId, session.InitialState.Identity,
                                session.Connection.LaunchRecoveryAuthority).ConfigureAwait(true);
                    }
                    else
                        await session.CloseAndReleaseAsync(operationId, actor.Actor, deadline.Token).ConfigureAwait(true);
                }
            }
        }

        if (captured.Target.Preset.Plan.Connection is EmulatorConnection.Launch && (adopted || launchStopped))
            await captured.Workspace.ClearLaunchReservationAsync(captured.Project, operationId).ConfigureAwait(true);

        if (adopted)
            return FeatureOutcome.Success(finished.Summary, new DebugResult(built, session.InitialState));
        if (!launchStopped)
        {
            if (finished.Code is "unauthorized" or "forbidden")
                return LaunchFailure(finished.Code, finished.Summary, built);
            return LaunchFailure(AdapterErrorCodes.UnknownOutcome,
                "The emulator launch was rejected and its worker exit could not be confirmed.", built, session.InitialState.Identity);
        }
        return LaunchFailure(finished.Code, finished.Summary, built);
    }

    private static OperationResult? CheckLaunch(CapturedLaunch captured, IRegistration projection, Guid operationId, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return OperationResult.Failure(operationId, "cancelled", "The debug launch was cancelled.");
        if (!projection.IsCurrentProject(captured.Project, captured.Address))
            return OperationResult.Failure(operationId, "stale_revision", "The captured project changed during the emulator operation.");
        if (!string.Equals(ProjectLaunchCatalog.CaptureActive(captured.Project.Path)?.Revision, captured.Target.Revision, StringComparison.Ordinal))
            return OperationResult.Failure(operationId, AdapterErrorCodes.RevisionConflict, "The launch preset changed during the emulator operation.");
        if (projection.IsTargetAttached(captured.Project.Id, captured.Target))
            return OperationResult.Failure(operationId, "emulator_session_exists", "This emulator target already has a live connection.");
        return captured.Workspace.IsSelectedPin(captured.Project, captured.Binding) ? null :
            OperationResult.Failure(operationId, AdapterErrorCodes.RevisionConflict, "The selected emulator bundle changed during the emulator operation.");
    }

    private static FeatureOutcome LaunchFailure(string code, string message, ProjectBuild.Result? build, SessionIdentity? outstandingLaunch = null) =>
        new(code, message, JsonSerializer.SerializeToElement(new DebugResult(build, null, outstandingLaunch), WireJson.Options));

    private sealed record CapturedLaunch(WorkspaceExplorer.Root Project, WorkbenchAddress Address, ProjectBuild? Build,
        ProjectLaunchCatalog.Active Target, Pin Binding, EmulatorWorkspace Workspace);
}
