using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using RetroIde.Application;
using RetroIde.Application.Workspaces;

namespace RetroIde.Workbench;

public sealed partial class WorkbenchViewModel
{
    private Guid? _buildProjectId;

    internal void SetBuildProject(Guid? rootId)
    {
        if (_buildProjectId == rootId)
            return;
        _buildProjectId = rootId;
        BuildProjectCommand.NotifyCanExecuteChanged();
    }

    private bool CanBuildProject() => _buildProjectId is not null;

    [RelayCommand(CanExecute = nameof(CanBuildProject), IncludeCancelCommand = true)]
    private async Task BuildProjectAsync(CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_buildProjectId is not { } project)
            return;
        var request = new ViewCommandRequested(Guid.NewGuid(), ProjectBuildFeatures.BuildId, Address, ViewKey,
            new ProjectBuildFeatures.ProjectInput(project), token);
        CommandRequested?.Invoke(this, request);
        if (request.Completion is { } completion)
            await completion.ConfigureAwait(true);
        else
            Receive(OperationResult.Failure(request.RequestId, "view_closed", "The workbench registration is no longer live."));
    }
}
