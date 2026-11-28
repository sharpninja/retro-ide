using RetroIde.Application.Workspaces;
using RetroIde.Emulation;

namespace RetroIde.Workbench;

internal static class WorkbenchText
{
    internal const string BrandingDescription = "branding.description";
    internal const string BrandingOpenRepository = "branding.open-repository";
    internal const string BrandingRepositoryUnavailable = "branding.repository-unavailable";
    internal const string FileMenu = "menu.file";
    internal const string ViewMenu = "menu.view";
    internal const string ProjectMenu = "menu.project";
    internal const string LanguageMenu = "menu.language";
    internal const string LanguageNewSymbol = "document.language.new-symbol";
    internal const string LanguageTools = "document.language.tools";
    internal const string LanguageNoResults = "document.language.no-results";
    internal const string LanguageProfiles = "language.profiles";
    internal const string LanguageRoot = "language.root";
    internal const string LanguageProfileId = "language.profile-id";
    internal const string LanguageExecutable = "language.executable";
    internal const string LanguageAssociations = "language.associations";
    internal const string LanguageArguments = "language.arguments";
    internal const string LanguageInitialization = "language.initialization";
    internal const string LanguageSettings = "language.settings";
    internal const string LanguageAdvanced = "language.advanced";
    internal const string LanguageConfiguration = "language.configuration";
    internal const string LanguageInvalidFields = "language.invalid-fields";
    internal const string LanguageNoOutput = "language.no-output";
    internal const string LanguageServerOutput = "language.server-output";
    internal const string LanguageProblemSource = "language.problem-source";
    internal const string BuildProblemSource = "build.problem-source";
    internal const string EmulationConnected = "pane.emulation.connected";
    internal const string EmulationDisconnected = "pane.emulation.disconnected";
    internal const string EmulationClosed = "pane.emulation.closed";
    internal const string EmulationWorkerFaulted = "pane.emulation.worker-faulted";
    internal const string EmulationEventStreamUnavailable = "pane.emulation.event-stream-unavailable";
    internal const string EmulationStatusUnavailable = "pane.emulation.status-unavailable";
    internal const string EmulationRunning = "pane.emulation.running";
    internal const string EmulationPaused = "pane.emulation.paused";
    internal const string EmulationStopped = "pane.emulation.stopped";

    internal static string EmulationLifecycle(SessionLifecycle lifecycle) => lifecycle switch
    {
        SessionLifecycle.Connected => EmulationConnected,
        SessionLifecycle.Disconnected => EmulationDisconnected,
        SessionLifecycle.Closed => EmulationClosed,
        SessionLifecycle.Faulted => EmulationWorkerFaulted,
        _ => EmulationStatusUnavailable,
    };

    internal static string EmulationExecution(ExecutionStatus execution) => execution switch
    {
        ExecutionStatus.Running => EmulationRunning,
        ExecutionStatus.Paused => EmulationPaused,
        ExecutionStatus.Stopped => EmulationStopped,
        _ => EmulationStatusUnavailable,
    };
    internal const string LanguageProblemLimit = "language.problem-limit";
    internal const string LanguageServerEditReviews = "language.server-edits.reviews";
    internal const string LanguageServerEditPreview = "language.server-edits.preview";
    internal const string LanguageServerEditIndicator = "language.server-edits.indicator";
    internal const string GitMenu = "menu.git";
    internal const string GitStaged = "git.status.group.staged";
    internal const string GitWorking = "git.status.group.working";
    internal const string GitConflicts = "git.status.group.conflicts";
    internal const string GitAbortExplanation = "git.operation.abort-explanation";
    internal const string GitSkipExplanation = "git.operation.skip-explanation";
    internal const string GitStartCheckout = "git.operation.start.checkout";
    internal const string GitStartTarget = "git.operation.start.target";
    internal const string GitStartKind = "git.operation.start.kind";
    internal const string GitStartMerge = "git.operation.start.merge";
    internal const string GitStartRebase = "git.operation.start.rebase";
    internal const string GitStartCherryPick = "git.operation.start.cherry-pick";
    internal const string GitStartRevert = "git.operation.start.revert";
    internal const string GitStartApply = "git.operation.start.apply";
    internal const string GitMainline = "git.operation.start.mainline";
    internal const string GitDetachedHead = "git.operation.start.detached";
    internal const string GitResetMode = "git.reset.mode";
    internal const string GitResetSoft = "git.reset.soft";
    internal const string GitResetMixed = "git.reset.mixed";
    internal const string GitResetHard = "git.reset.hard";
    internal const string GitResetSoftEffect = "git.reset.soft-effect";
    internal const string GitResetMixedEffect = "git.reset.mixed-effect";
    internal const string GitResetHardEffect = "git.reset.hard-effect";
    internal const string GitResetIndexPaths = "git.reset.index-paths";
    internal const string GitResetTrackedPaths = "git.reset.tracked-paths";
    internal const string GitResetBlockedPaths = "git.reset.blocked-paths";
    internal const string GitResetApply = "git.reset.apply";
    internal const string GitStashTitle = "git.stash.title";
    internal const string GitStashMessage = "git.stash.message";
    internal const string GitStashUntracked = "git.stash.untracked";
    internal const string GitStashIndex = "git.stash.index";
    internal const string GitPatchTitle = "git.patch.title";
    internal const string GitSubmodulesTitle = "git.submodule.title";
    internal const string GitSubmoduleEmpty = "git.submodule.empty";
    internal const string GitSubmoduleConflicted = "git.submodule.state.conflicted";
    internal const string GitSubmoduleUnavailable = "git.submodule.state.unavailable";
    internal const string GitSubmoduleUnconfigured = "git.submodule.state.unconfigured";
    internal const string GitSubmoduleConfigured = "git.submodule.state.configured";
    internal const string GitSubmoduleDifferentHead = "git.submodule.state.different-head";
    internal const string GitSubmoduleCurrent = "git.submodule.state.current";
    internal const string GitSubmoduleDirty = "git.submodule.state.dirty";
    internal const string GitSubmoduleIndexCommit = "git.submodule.index-commit";
    internal const string GitSubmoduleHead = "git.submodule.head";
    internal const string GitLfsTitle = "git.lfs.title";
    internal const string GitTerminalTitle = "git.terminal.title";
    internal const string GitLfsUnavailable = "git.lfs.unavailable";
    internal const string GitLfsFilterConfigured = "git.lfs.filter.configured";
    internal const string GitLfsFilterMissing = "git.lfs.filter.missing";
    internal const string GitLfsRemote = "git.lfs.remote";
    internal const string GitLfsMaterialized = "git.lfs.materialized";
    internal const string GitLfsCached = "git.lfs.cached";
    internal const string GitLfsPointer = "git.lfs.pointer";
    internal const string GitPatchIndex = "git.patch.index";
    internal const string GitPatchWorktree = "git.patch.worktree";
    internal const string GitPatchLayer = "git.patch.layer";
    internal const string GitPatchPaths = "git.patch.paths";
    internal const string GitPatchEmpty = "git.patch.empty";
    internal const string GitPatchFileError = "git.patch.file-error";
    private const string GitMergeOperation = "git.operation.merge";
    private const string GitRebaseOperation = "git.operation.rebase";
    private const string GitCherryPickOperation = "git.operation.cherry-pick";
    private const string GitRevertOperation = "git.operation.revert";
    private const string GitOtherOperation = "git.operation.other";
    internal const string GitDiffTitle = "git.diff.title";
    private const string GitBlameTitle = "git.blame.title";
    internal const string GitBlameWorking = "git.blame.working-file";
    internal const string GitBlameLine = "git.blame.line";
    internal const string GitBlameAuthor = "git.blame.author";
    internal const string GitBlameCommit = "git.blame.commit";
    internal const string GitBlameSource = "git.blame.source";
    internal const string GitBlameUncommitted = "git.blame.uncommitted";
    internal const string GitDiffStaged = "git.diff.layer.staged";
    internal const string GitDiffWorking = "git.diff.layer.working";
    internal const string GitDiffHunks = "git.diff.hunks";
    internal const string GitBadgeTracked = "explorer.git.tracked";
    internal const string GitBadgeUntracked = "explorer.git.untracked";
    internal const string GitBadgeIgnored = "explorer.git.ignored";
    internal const string GitBadgeModified = "explorer.git.modified";
    internal const string GitBadgeStaged = "explorer.git.staged";
    internal const string GitBadgeStagedModified = "explorer.git.staged-modified";
    internal const string GitBadgeConflicted = "explorer.git.conflicted";
    internal const string GitInitAction = "git.setup.initialize";
    internal const string GitCloneAction = "git.setup.clone";
    internal const string GitSetupSource = "git.setup.source";
    internal const string GitSetupDestination = "git.setup.destination";
    internal const string GitSetupBrowse = "git.setup.browse";
    internal const string GitSetupBrowseError = "git.setup.browse-error";
    internal const string GitSetupCancel = "git.setup.cancel";
    internal const string GitCommitMessage = "git.commit.message";
    internal const string GitAmendNotice = "git.commit.amend-notice";
    internal const string GitNoCommit = "git.commit.no-head";
    internal const string GitNoStagedChanges = "git.commit.no-staged-changes";
    internal const string GitHistoryTitle = "git.history.title";
    internal const string GitHistoryRefs = "git.history.refs";
    internal const string GitHistoryGraph = "git.history.graph";
    internal const string GitHistoryWorktrees = "git.history.worktrees";
    internal const string GitWorktreeNewBranch = "git.worktree.branch.new";
    internal const string GitWorktreeExistingBranch = "git.worktree.branch.existing";
    internal const string GitWorktreePrimary = "git.worktree.state.primary";
    internal const string GitWorktreeLocked = "git.worktree.state.locked";
    internal const string GitWorktreePrunable = "git.worktree.state.prunable";
    internal const string GitWorktreeLockReason = "git.worktree.lock.reason";
    internal const string GitWorktreeRemoveConfirmation = "git.worktree.remove.confirmation";
    internal const string GitBranchName = "git.branch.name";
    internal const string GitTagName = "git.tag.name";
    internal const string GitTagObject = "git.tag.object";
    internal const string GitTagTarget = "git.tag.target";
    internal const string GitTagAuthor = "git.tag.author";
    internal const string GitTagDate = "git.tag.date";
    internal const string GitTagAnnotation = "git.tag.annotation";
    internal const string GitBranchCheckout = "git.branch.checkout";
    internal const string GitRemoteTitle = "git.remotes.title";
    internal const string GitRemoteName = "git.remotes.name";
    internal const string GitRemoteUrl = "git.remotes.url";
    internal const string GitRemotePush = "git.remotes.push-url";
    internal const string GitRemoteClose = "git.remotes.close";
    internal const string GitSyncLocalBranch = "git.remotes.local-branch";
    internal const string GitSyncRemoteBranch = "git.remotes.remote-branch";
    internal const string GitSyncStrategy = "git.remotes.strategy";
    internal const string GitSyncFastForward = "git.remotes.fast-forward";
    internal const string GitSyncMerge = "git.remotes.merge";
    internal const string GitSyncRebase = "git.remotes.rebase";
    internal const string GitSyncForceWithLease = "git.remotes.force-with-lease";
    internal const string GitSyncExpectedRemoteHead = "git.remotes.expected-remote-head";
    internal const string GitUpstreamClear = "git.upstream.clear";
    private const string GitDivergence = "git.remotes.divergence";
    internal const string SearchQuery = "editor.search.query";
    internal const string SearchReplacement = "editor.search.replacement";
    internal const string SearchMatchCase = "editor.search.match-case";
    internal const string FocusSelector = "toolbar.focus.selector";
    internal const string NoEmulator = "status.no-emulator";
    internal const string ExplorerLoading = "explorer.branch.loading";
    internal const string ExplorerUnavailable = "explorer.branch.unavailable";

    private const string FolderRoot = "explorer.root.folder";
    private const string ProjectRoot = "explorer.root.project";
    private const string UnavailableRoot = "explorer.root.unavailable";

    internal static string LanguageState(string state) => state switch
    {
        "starting" or "running" or "stopped" or "faulted" => "language.state." + state,
        _ => "language.state.unknown",
    };

    internal static string LanguageSeverity(int? severity) => severity switch
    {
        1 => "language.severity.error",
        2 => "language.severity.warning",
        3 => "language.severity.information",
        4 => "language.severity.hint",
        _ => "language.severity.diagnostic",
    };

    internal static IReadOnlyList<string> Required { get; } =
        [FileMenu, ViewMenu, ProjectMenu, LanguageMenu,
            LanguageProfiles, LanguageRoot, LanguageProfileId, LanguageExecutable, LanguageAssociations, LanguageArguments,
            LanguageInitialization, LanguageSettings, LanguageAdvanced, LanguageConfiguration, LanguageInvalidFields,
            LanguageNoOutput, LanguageServerOutput, LanguageProblemSource, BuildProblemSource, LanguageProblemLimit,
            EmulationConnected, EmulationDisconnected, EmulationClosed, EmulationWorkerFaulted, EmulationEventStreamUnavailable,
            EmulationStatusUnavailable, EmulationRunning, EmulationPaused, EmulationStopped,
            LanguageServerEditReviews, LanguageServerEditPreview, LanguageServerEditIndicator,
            LanguageState("starting"), LanguageState("running"), LanguageState("stopped"), LanguageState("faulted"), LanguageState(""),
            LanguageSeverity(1), LanguageSeverity(2), LanguageSeverity(3), LanguageSeverity(4), LanguageSeverity(null), LanguageNewSymbol, LanguageTools, LanguageNoResults, SearchQuery, SearchReplacement, SearchMatchCase, FocusSelector, NoEmulator,
            ExplorerLoading, ExplorerUnavailable, GitMenu, GitStaged, GitWorking, GitConflicts, GitDiffStaged, GitDiffWorking, GitDiffHunks,
            GitBlameWorking, GitBlameLine, GitBlameAuthor, GitBlameCommit, GitBlameSource, GitBlameUncommitted,
            GitAbortExplanation, GitSkipExplanation, GitMergeOperation, GitRebaseOperation, GitCherryPickOperation, GitRevertOperation, GitOtherOperation,
            GitStartCheckout, GitStartTarget, GitStartKind, GitStartMerge, GitStartRebase, GitStartCherryPick, GitStartRevert,
            GitStartApply, GitMainline, GitDetachedHead,
            GitResetMode, GitResetSoft, GitResetMixed, GitResetHard, GitResetSoftEffect, GitResetMixedEffect, GitResetHardEffect,
            GitResetIndexPaths, GitResetTrackedPaths, GitResetBlockedPaths, GitResetApply,
            GitStashTitle, GitStashMessage, GitStashUntracked, GitStashIndex,
            BrandingDescription, BrandingOpenRepository, BrandingRepositoryUnavailable,
            GitPatchTitle, GitPatchIndex, GitPatchWorktree, GitPatchLayer, GitPatchPaths, GitPatchEmpty, GitPatchFileError,
            GitSubmodulesTitle, GitSubmoduleEmpty, GitSubmoduleConflicted, GitSubmoduleUnavailable, GitSubmoduleUnconfigured,
            GitSubmoduleConfigured, GitSubmoduleDifferentHead, GitSubmoduleCurrent, GitSubmoduleDirty, GitSubmoduleIndexCommit, GitSubmoduleHead,
            GitLfsTitle, GitLfsUnavailable, GitLfsFilterConfigured, GitLfsFilterMissing, GitLfsRemote, GitLfsMaterialized, GitLfsCached, GitLfsPointer,
            GitInitAction, GitCloneAction, GitSetupSource, GitSetupDestination, GitSetupBrowse, GitSetupBrowseError, GitSetupCancel,
            GitCommitMessage, GitAmendNotice, GitNoCommit, GitNoStagedChanges,
            GitHistoryTitle, GitHistoryRefs, GitHistoryGraph, GitHistoryWorktrees,
            GitWorktreeNewBranch, GitWorktreeExistingBranch, GitWorktreePrimary, GitWorktreeLocked,
            GitWorktreePrunable, GitWorktreeLockReason, GitWorktreeRemoveConfirmation,
            GitBranchName, GitBranchCheckout,
            GitTagName, GitTagObject, GitTagTarget, GitTagAuthor, GitTagDate, GitTagAnnotation,
            GitRemoteTitle, GitRemoteName, GitRemoteUrl, GitRemotePush, GitRemoteClose, GitUpstreamClear,
            GitSyncLocalBranch, GitSyncRemoteBranch, GitSyncStrategy, GitSyncFastForward, GitSyncMerge, GitSyncRebase,
            GitSyncForceWithLease, GitSyncExpectedRemoteHead,
            GitBadgeTracked, GitBadgeUntracked, GitBadgeIgnored, GitBadgeModified, GitBadgeStaged, GitBadgeStagedModified, GitBadgeConflicted];

    internal static string ExplorerRoot(WorkbenchLocalization localization, WorkspaceExplorer.RootKind kind, string path, bool unavailable)
    {
        var title = localization.Text(kind == WorkspaceExplorer.RootKind.Project ? ProjectRoot : FolderRoot,
            new Dictionary<string, object>(StringComparer.Ordinal) { ["path"] = path });
        return unavailable
            ? localization.Text(UnavailableRoot, new Dictionary<string, object>(StringComparer.Ordinal) { ["root"] = title })
            : title;
    }

    internal static string PaneTitle(string id) => $"pane.{id}.title";

    internal static string GitOperation(WorkbenchLocalization localization, string kind) => localization.Text(kind switch
    {
        "merge" => GitMergeOperation,
        "rebase" => GitRebaseOperation,
        "cherry-pick" => GitCherryPickOperation,
        "revert" => GitRevertOperation,
        _ => GitOtherOperation,
    });

    internal static string GitRemoteDivergence(WorkbenchLocalization localization, int ahead, int behind) =>
        localization.Text(GitDivergence, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["ahead"] = ahead, ["behind"] = behind,
        });

    internal static string GitDiffName(WorkbenchLocalization localization, string path, string layer) =>
        localization.Text(GitDiffTitle, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["path"] = path,
            ["layer"] = localization.Text(string.Equals(layer, "staged", StringComparison.Ordinal) ? GitDiffStaged : GitDiffWorking),
        });

    internal static string GitTerminalName(WorkbenchLocalization localization, string path) =>
        localization.Text(GitTerminalTitle, new Dictionary<string, object>(StringComparer.Ordinal) { ["path"] = path });

    internal static string GitBlameName(WorkbenchLocalization localization, string path) =>
        localization.Text(GitBlameTitle, new Dictionary<string, object>(StringComparer.Ordinal) { ["path"] = path });

    internal static string PaneDescription(string id) => $"pane.{id}.description";
}
