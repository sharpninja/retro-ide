using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using RetroIde.Application;
using RetroIde.Application.Workspaces;

namespace RetroIde.Workbench;

public sealed partial class WorkbenchViewModel
{
    private (Guid? Project, bool Build, bool Debug, bool Reattach) _projectCommands;

    internal void SetBuildProject(Guid? rootId, bool build = false, bool debug = false, bool reattach = false)
    {
        var next = (rootId, build, debug, reattach);
        if (_projectCommands == next)
            return;
        _projectCommands = next;
        BuildProjectCommand.NotifyCanExecuteChanged();
        StartDebuggingCommand.NotifyCanExecuteChanged();
        ReattachEmulatorCommand.NotifyCanExecuteChanged();
    }

    private bool CanBuildProject() => _projectCommands.Build;
    private bool CanStartDebugging() => _projectCommands.Debug;
    private bool CanReattachEmulator() => _projectCommands.Reattach;

    [RelayCommand(CanExecute = nameof(CanBuildProject), IncludeCancelCommand = true)]
    private Task BuildProjectAsync(CancellationToken token) => RunProjectCommandAsync(ProjectBuildFeatures.BuildId, token);

    [RelayCommand(CanExecute = nameof(CanStartDebugging), IncludeCancelCommand = true)]
    private Task StartDebuggingAsync(CancellationToken token) => RunProjectCommandAsync(ProjectBuildFeatures.StartDebuggingId, token);

    [RelayCommand(CanExecute = nameof(CanReattachEmulator), IncludeCancelCommand = true)]
    private Task ReattachEmulatorAsync(CancellationToken token) => RunProjectCommandAsync(ProjectBuildFeatures.ReattachId, token);

    private async Task RunProjectCommandAsync(string commandId, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();
        var allowed = commandId switch
        {
            ProjectBuildFeatures.BuildId => CanBuildProject(),
            ProjectBuildFeatures.StartDebuggingId => CanStartDebugging(),
            ProjectBuildFeatures.ReattachId => CanReattachEmulator(),
            _ => false,
        };
        if (!allowed || _projectCommands.Project is not { } project)
            return;
        var request = new ViewCommandRequested(Guid.NewGuid(), commandId, Address, ViewKey,
            new ProjectBuildFeatures.ProjectInput(project), token);
        CommandRequested?.Invoke(this, request);
        if (request.Completion is { } completion)
            await completion.ConfigureAwait(true);
        else
            Receive(OperationResult.Failure(request.RequestId, "view_closed", "The workbench registration is no longer live."));
    }
}
