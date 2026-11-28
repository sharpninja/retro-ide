using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Dock.Avalonia.Controls;
using Microsoft.Extensions.Logging;
using RetroIde.Application;
using RetroIde.Application.Git;

namespace RetroIde.Workbench;

/// <summary>The main desktop entry point with an MDI Dock surface and shared command bindings.</summary>
/// <remarks>TEST-RETRO-007#ac-test-toolkit-bindings</remarks>
public sealed partial class WorkbenchWindow : Window
{
    private readonly WorkbenchSession _session;
    private readonly LayoutStore? _layouts;
    private readonly ILogger _logger;
    private CancellationTokenSource? _closeSave;
    private bool _replayingClose;
    private bool _closed;

    /// <summary>Creates the desktop presentation for a live workbench session.</summary>
    public WorkbenchWindow(WorkbenchSession session, LayoutStore? layouts = null)
    {
        _session = session;
        _layouts = layouts;
        _logger = session.Logs.CreateLogger<WorkbenchWindow>();
        DataContext = session.View;
        Title = BrandingPanel.ProductName;
        Icon = BrandingPanel.CreateIcon();
        Width = 1200;
        Height = 780;
        MinWidth = 750;
        MinHeight = 480;

        var localization = session.Localization;
        var focusDescriptor = WorkbenchCommands.FocusTool;
        CommandPresentation = CommandPresentation.Create(focusDescriptor, localization);
        var focusCommand = session.View.FocusCommand;
        FocusMenu = new MenuItem
        {
            Header = CommandPresentation.Label,
            Icon = CreateIcon(),
            InputGesture = CommandPresentation.Gesture,
            Command = focusCommand,
        };
        AutomationProperties.SetAutomationId(FocusMenu, session.Registry.FocusTool.Id + ".menu");
        void UpdateFocusEligibility(object? _, EventArgs args) => FocusMenu.IsEnabled = focusCommand.CanExecute(null);
        focusCommand.CanExecuteChanged += UpdateFocusEligibility;
        UpdateFocusEligibility(null, EventArgs.Empty);
        Closed += (_, _) => focusCommand.CanExecuteChanged -= UpdateFocusEligibility;
        var viewMenu = new MenuItem
        {
            ItemsSource = new[]
            {
                FocusMenu,
                CommandPresentation.CreateMenuItem(WorkbenchCommands.OpenEmulators, session.EmulatorsView.OpenPaneCommand, localization),
                CommandPresentation.CreateMenuItem(WorkbenchCommands.OpenLanguageServers, session.LanguageServersView.OpenPaneCommand, localization),
                CommandPresentation.CreateMenuItem(WorkbenchCommands.OpenProblems, session.ProblemsView.OpenPaneCommand, localization),
                CreateLanguageMenu(session),
            },
        };
        localization.Observe(viewMenu, () => viewMenu.Header = localization.Text(WorkbenchText.ViewMenu));
        var menu = new Menu
        {
            ItemsSource = new[]
            {
                ExplorerPane.CreateFileMenu(session.ExplorerView), viewMenu, CreateProjectMenu(session),
                SourceControlPane.CreateMenu(session.SourceControl),
            },
        };

        FocusButtonLabel = new TextBlock { Text = CommandPresentation.Label };
        FocusButtonShortcut = new TextBlock { Text = CommandPresentation.Shortcut, Opacity = 0.62 };
        FocusButtonIcon = CreateIcon();
        var translatedIcon = new Image { Width = 16, Height = 16, IsVisible = false };
        var iconFrame = new Grid { Children = { FocusButtonIcon, translatedIcon } };
        FocusButton = new Button
        {
            Command = focusCommand,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { iconFrame, FocusButtonLabel, FocusButtonShortcut },
            },
        };
        AutomationProperties.SetAutomationId(FocusButton, session.Registry.FocusTool.Id + ".toolbar");
        AutomationProperties.SetName(FocusButton, CommandPresentation.Label);
        ToolTip.SetTip(FocusButton, $"{CommandPresentation.Label} ({CommandPresentation.Shortcut})");
        localization.Observe(FocusButton, () =>
        {
            var presentation = CommandPresentation.Create(focusDescriptor, localization);
            CommandPresentation = presentation;
            FocusButtonLabel.Text = presentation.Label;
            FocusButtonShortcut.Text = presentation.Shortcut;
            FocusButtonIcon.Data = presentation.IconGeometry;
            FocusButtonIcon.IsVisible = presentation.Image is null;
            translatedIcon.Source = presentation.Image;
            translatedIcon.IsVisible = presentation.Image is not null;
            FocusMenu.Header = presentation.Label;
            FocusMenu.Icon = presentation.CreateIcon(16);
            AutomationProperties.SetName(FocusMenu, presentation.Label);
            AutomationProperties.SetName(FocusButton, presentation.Label);
            ToolTip.SetTip(FocusButton, $"{presentation.Label} ({presentation.Shortcut})");
        });
        ApplyLanguageDirection(this, localization);
        FocusShortcut = AddFocusShortcut(this);
        ExplorerPane.RegisterShortcuts(this, session.ExplorerView);
        SourceControlPane.RegisterShortcuts(this, session.SourceControl);
        RegisterPaneShortcuts(this);
        session.ExplorerView.PickDirectoryAsync = PickWorkspaceDirectoryAsync;
        session.SourceControl.PromptSetupAsync = PromptGitSetupAsync;
        session.SourceControl.PromptCommitAsync = PromptGitCommitAsync;
        session.SourceControl.PromptRecoveryAsync = PromptGitRecoveryAsync;
        session.SourceControl.PromptStashesAsync = ShowGitStashesAsync;
        session.SourceControl.PromptPatchesAsync = ShowGitPatchesAsync;
        session.SourceControl.PromptSubmodulesAsync = ShowGitSubmodulesAsync;
        session.SourceControl.PromptLfsAsync = ShowGitLfsAsync;
        session.Layout.Factory.DefaultHostWindowLocator = () =>
        {
            var floating = new HostWindow { Icon = BrandingPanel.CreateIcon() };
            ApplyLanguageDirection(floating, localization);
            AddFocusShortcut(floating);
            ExplorerPane.RegisterShortcuts(floating, session.ExplorerView);
            SourceControlPane.RegisterShortcuts(floating, session.SourceControl);
            RegisterPaneShortcuts(floating);
            TrackFloatingInteraction(floating);
            return floating;
        };
        // Dock initializes its locator when the layout is created, before the workbench binds commands.
        session.Layout.Factory.HostWindowLocator![nameof(Dock.Model.Core.IDockWindow)] = session.Layout.Factory.DefaultHostWindowLocator;

        _desktopSurface = BuildSurface(session, menu, FocusButton);
        _surface = new Grid { Children = { _desktopSurface } };
        Content = _surface;
        Opened += (_, _) =>
        {
            if (_startupSplash is null)
                session.Layout.ShowFloatingLayouts();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _closeSave?.Cancel();
            session.ExplorerView.PickDirectoryAsync = null;
            session.SourceControl.PromptSetupAsync = null;
            session.SourceControl.PromptCommitAsync = null;
            session.SourceControl.PromptRecoveryAsync = null;
            session.SourceControl.PromptStashesAsync = null;
            session.SourceControl.PromptPatchesAsync = null;
            session.SourceControl.PromptSubmodulesAsync = null;
            session.SourceControl.PromptLfsAsync = null;
            session.Controller.Unregister(session.View);
        };

        PathIcon CreateIcon() => new() { Width = 16, Height = 16, Data = CommandPresentation.IconGeometry };

        KeyBinding AddFocusShortcut(Window surface) => RegisterShortcut(surface, focusCommand, CommandPresentation.Gesture);

        void RegisterPaneShortcuts(Window surface)
        {
            RegisterShortcut(surface, session.EmulatorsView.OpenPaneCommand, KeyGesture.Parse(WorkbenchCommands.OpenEmulators.EffectiveGesture));
            RegisterShortcut(surface, session.LanguageServersView.OpenPaneCommand, KeyGesture.Parse(WorkbenchCommands.OpenLanguageServers.EffectiveGesture));
            RegisterShortcut(surface, session.ProblemsView.OpenPaneCommand, KeyGesture.Parse(WorkbenchCommands.OpenProblems.EffectiveGesture));
            RegisterShortcut(surface, session.View.BuildProjectCommand, KeyGesture.Parse(WorkbenchCommands.BuildProject.EffectiveGesture));
            RegisterShortcut(surface, session.View.StartDebuggingCommand, KeyGesture.Parse(WorkbenchCommands.StartDebugging.EffectiveGesture));
            RegisterShortcut(surface, session.View.ReattachEmulatorCommand, KeyGesture.Parse(WorkbenchCommands.ReattachEmulator.EffectiveGesture));
        }
    }

    private static void ApplyLanguageDirection(Window window, WorkbenchLocalization localization)
    {
        Apply(null, EventArgs.Empty);
        window.Opened += (_, _) =>
        {
            localization.Changed += Apply;
            Apply(null, EventArgs.Empty);
        };
        window.Closed += (_, _) => localization.Changed -= Apply;

        void Apply(object? sender, EventArgs args) => window.FlowDirection = localization.State.RightToLeft
            ? FlowDirection.RightToLeft
            : FlowDirection.LeftToRight;
    }

    private static MenuItem CreateProjectMenu(WorkbenchSession session)
    {
        var menu = new MenuItem
        {
            ItemsSource = new[]
            {
                CommandPresentation.CreateMenuItem(WorkbenchCommands.BuildProject, session.View.BuildProjectCommand, session.Localization),
                CommandPresentation.CreateMenuItem(WorkbenchCommands.StartDebugging, session.View.StartDebuggingCommand, session.Localization),
                CommandPresentation.CreateMenuItem(WorkbenchCommands.ReattachEmulator, session.View.ReattachEmulatorCommand, session.Localization),
            },
        };
        session.Localization.Observe(menu, () => menu.Header = session.Localization.Text(WorkbenchText.ProjectMenu));
        return menu;
    }

    private static MenuItem CreateLanguageMenu(WorkbenchSession session)
    {
        var localization = session.Localization;
        var menu = new MenuItem
        {
            ItemsSource = localization.State.AvailableLocales.Select(tag =>
            {
                var culture = System.Globalization.CultureInfo.GetCultureInfo(tag);
                var entry = new MenuItem { Header = culture.NativeName, Command = session.View.SetDisplayLanguageCommand, CommandParameter = tag };
                AutomationProperties.SetAutomationId(entry, "workbench.language." + tag);
                return entry;
            }).ToArray(),
        };
        localization.Observe(menu, () => menu.Header = localization.Text(WorkbenchText.LanguageMenu));
        return menu;
    }

    private async Task<string?> PickWorkspaceDirectoryAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested || !StorageProvider.CanPickFolder)
            return null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions()).ConfigureAwait(true);
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private async Task<GitSetupDialog.Choice?> PromptGitSetupAsync(bool clone, CancellationToken token)
    {
        if (token.IsCancellationRequested || _closed)
            return null;

        var dialog = new GitSetupDialog(_session.Localization, clone, _logger) { FlowDirection = FlowDirection };
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible)
                dialog.Close();
        }));
        return await dialog.ShowDialog<GitSetupDialog.Choice?>(this).ConfigureAwait(true);
    }

    private async Task<string?> PromptGitCommitAsync(GitCommitOperations.CommitState state, bool amend, CancellationToken token)
    {
        if (token.IsCancellationRequested || _closed)
            return null;

        var dialog = new GitCommitDialog(_session.Localization, state, amend) { FlowDirection = FlowDirection };
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible)
                dialog.Close();
        }));
        return await dialog.ShowDialog<string?>(this).ConfigureAwait(true);
    }

    private async Task<bool> PromptGitRecoveryAsync(GitOperationRecovery.State state, GitOperationRecovery.Action action, CancellationToken token)
    {
        if (token.IsCancellationRequested || _closed)
            return false;
        var dialog = new GitRecoveryDialog(_session.Localization, state, action) { FlowDirection = FlowDirection };
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible)
                dialog.Close(false);
        }));
        return await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
    }

    private Task ShowGitStashesAsync(CancellationToken token) =>
        ShowGitDialogAsync(() => new GitStashDialog(_session.SourceControl), token);

    private Task ShowGitSubmodulesAsync(CancellationToken token) =>
        ShowGitDialogAsync(() => new GitSubmoduleDialog(_session.SourceControl), token);

    private Task ShowGitLfsAsync(CancellationToken token) =>
        ShowGitDialogAsync(() => new GitLfsDialog(_session.SourceControl), token);

    private async Task ShowGitDialogAsync(Func<Window> create, CancellationToken token)
    {
        if (token.IsCancellationRequested || _closed)
            return;
        var dialog = create();
        dialog.FlowDirection = FlowDirection;
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible)
                dialog.Close();
        }));
        await dialog.ShowDialog(this).ConfigureAwait(true);
    }

    private async Task ShowGitPatchesAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested || _closed)
            return;
        var view = _session.SourceControl;
        var dialog = new GitPatchDialog(view) { FlowDirection = FlowDirection };
        var pick = view.PickPatchAsync;
        var save = view.SavePatchAsync;
        view.PickPatchAsync ??= dialog.PickAsync;
        view.SavePatchAsync ??= dialog.SaveAsync;
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible)
                dialog.Close();
        }));
        try { await dialog.ShowDialog(this).ConfigureAwait(true); }
        finally
        {
            view.PickPatchAsync = pick;
            view.SavePatchAsync = save;
        }
    }

    private void TrackFloatingInteraction(HostWindow floating)
    {
        floating.Closing += (_, args) =>
        {
            if (_closeSave is not null && args.CloseReason is not
                (WindowCloseReason.OwnerWindowClosing or WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown))
                args.Cancel = true;
        };
        floating.Opened += (_, _) =>
        {
            var interaction = _session.Interaction;
            var cursor = interaction.Attach(InteractionBlocks.WorkbenchScope, floating);
            IDisposable? blockedInput = null;
            interaction.Changed += UpdateInput;
            UpdateInput(null, EventArgs.Empty);
            floating.Closed += (_, _) =>
            {
                interaction.Changed -= UpdateInput;
                blockedInput?.Dispose();
                cursor.Dispose();
            };

            void UpdateInput(object? sender, EventArgs args)
            {
                if (interaction.IsBlocked(InteractionBlocks.WorkbenchScope))
                    blockedInput ??= floating.SetValue(InputElement.IsEnabledProperty, false, BindingPriority.Animation);
                else
                {
                    blockedInput?.Dispose();
                    blockedInput = null;
                }
            }
        };
    }

    internal static KeyBinding RegisterShortcut(Window surface, ICommand command, KeyGesture gesture)
    {
        if (surface.KeyBindings.Any(binding => Equals(binding.Gesture, gesture)))
            throw new InvalidOperationException($"Conflicting shortcut in the workbench scope: {gesture}");

        var shortcut = new KeyBinding { Command = command, Gesture = gesture };
        surface.KeyBindings.Add(shortcut);
        return shortcut;
    }

    /// <inheritdoc />
    protected override void OnClosing(WindowClosingEventArgs args)
    {
        base.OnClosing(args);
        if (args.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) &&
            _session.Documents.HasUnsavedDocuments)
        {
            args.Cancel = true;
            _session.View.Receive(OperationResult.Failure(Guid.NewGuid(), "unsaved", "Save open documents before closing Retro IDE."));
            return;
        }

        if (args.Cancel || _replayingClose ||
            args.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown ||
            (_layouts is null && _session.ExplorerStore is null && !_session.EmulatorsView.IsBusy && _closeSave is null))
            return; // A forced shutdown can proceed; Closed cancels any pending save.

        args.Cancel = true;
        if (_closeSave is null)
        {
            _closeSave = new CancellationTokenSource();
            _ = SaveStateAndCloseAsync(_closeSave);
        }
    }

    private async Task SaveStateAndCloseAsync(CancellationTokenSource closeSave)
    {
        var interaction = _session.Interaction;
        try
        {
            interaction.Begin(InteractionBlocks.WorkbenchScope);
            var token = closeSave.Token;
            // The pane delivers its final result and clears its wait state on the UI dispatcher.
            await _session.EmulatorsView.CancelActiveCommandAsync().WaitAsync(token).ConfigureAwait(true);
            if (_layouts is { } layouts)
            {
                var snapshot = _session.Layout.Capture();
                await SaveStateAsync(() => layouts.Save(snapshot, token), "layout", token).ConfigureAwait(true);
            }
            if (_session.ExplorerStore is { } workspace)
            {
                var snapshot = _session.Explorer.Snapshot();
                await SaveStateAsync(() => workspace.Save(snapshot, token), "workspace state", token).ConfigureAwait(true);
            }
            token.ThrowIfCancellationRequested();
            await _session.Controller.DrainGitRefreshAsync(_session.View).ConfigureAwait(true);

            // Leave the original Closing callback before replaying it. Hold the block
            // until the replay completes so the saved dock layout cannot be edited in between.
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (_closed)
                return;

            _replayingClose = true;
            try { Close(); }
            finally { _replayingClose = false; }
        }
        catch (OperationCanceledException) when (closeSave.IsCancellationRequested) { }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            RuntimeFailures.Report(_logger, error, "desktop close preparation");
            if (!_closed)
            {
                try
                {
                    _session.View.Receive(OperationResult.Failure(Guid.NewGuid(), "internal_error",
                        "Retro IDE could not close. The workbench remains open. Check the application log for details."));
                }
                catch (Exception notificationError) when (RuntimeFailures.CanRecover(notificationError))
                {
                    RuntimeFailures.Report(_logger, notificationError, "desktop close failure notification");
                }
            }
        }
        finally
        {
            _closeSave = null;
            closeSave.Dispose();
            try { interaction.End(InteractionBlocks.WorkbenchScope); }
            catch (Exception error) when (RuntimeFailures.CanRecover(error))
            {
                RuntimeFailures.Report(_logger, error, "desktop close interaction cleanup");
            }
        }
    }

    private async Task SaveStateAsync(Action save, string name, CancellationToken token)
    {
        try { await Task.Run(save, token).ConfigureAwait(true); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RuntimeFailures.Report(_logger, error, $"save desktop {name}", LogLevel.Warning);
        }
    }

    private static DockPanel BuildSurface(WorkbenchSession session, Menu menu, Button focusButton)
    {
        var tools = session.Layout.Tools.ToArray();
        var picker = new ComboBox
        {
            ItemsSource = tools.Select(tool => tool.Title).ToArray(),
            SelectedIndex = Array.FindIndex(tools, tool => string.Equals(tool.Id, session.View.FocusTarget, StringComparison.Ordinal)),
            MinWidth = 162,
        };
        var refreshing = false;
        picker.SelectionChanged += (_, _) =>
        {
            if (!refreshing)
                session.View.FocusTarget = picker.SelectedIndex >= 0 ? tools[picker.SelectedIndex].Id : null;
        };
        session.Localization.Observe(picker, () =>
        {
            refreshing = true;
            try
            {
                picker.ItemsSource = tools.Select(tool => session.Localization.Text(WorkbenchText.PaneTitle(tool.Id))).ToArray();
                picker.SelectedIndex = Array.FindIndex(tools, tool => string.Equals(tool.Id, session.View.FocusTarget, StringComparison.Ordinal));
                AutomationProperties.SetName(picker, session.Localization.Text(WorkbenchText.FocusSelector));
            }
            finally { refreshing = false; }
        });

        var buildButton = CommandPresentation.CreateButton(WorkbenchCommands.BuildProject, session.View.BuildProjectCommand, session.Localization);
        var buildArea = session.Interaction.Wrap(WorkbenchCommands.BuildProject.Id, buildButton);
        var debugButton = CommandPresentation.CreateButton(WorkbenchCommands.StartDebugging, session.View.StartDebuggingCommand, session.Localization);
        var debugArea = session.Interaction.Wrap(WorkbenchCommands.BuildProject.Id, debugButton);
        var reattachButton = CommandPresentation.CreateButton(WorkbenchCommands.ReattachEmulator, session.View.ReattachEmulatorCommand, session.Localization);
        var reattachArea = session.Interaction.Wrap(WorkbenchCommands.BuildProject.Id, reattachButton);
        var commandBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(10, 6),
            Children = { picker, focusButton, buildArea, debugArea, reattachArea, LanguagePanes.CreateServerEditIndicator(session.LanguageServersView) },
        };

        var status = new TextBlock { Margin = new Thickness(12, 4), TextTrimming = TextTrimming.CharacterEllipsis };
        IDisposable? statusBinding = null;
        session.Localization.Observe(status, () =>
        {
            var fallback = session.Localization.Text(WorkbenchText.NoEmulator);
            statusBinding?.Dispose();
            statusBinding = status.Bind(TextBlock.TextProperty,
                new Binding(nameof(WorkbenchViewModel.LastResult) + "." + nameof(OperationResult.Summary))
                {
                    FallbackValue = fallback,
                    TargetNullValue = fallback,
                });
        });
        var dock = new DockControl
        {
            Layout = session.Layout.Root,
            Factory = session.Layout.Factory,
            InitializeLayout = false,
        };

        var shell = new DockPanel();
        DockPanel.SetDock(menu, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(commandBar, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(status, Avalonia.Controls.Dock.Bottom);
        shell.Children.Add(menu);
        shell.Children.Add(commandBar);
        shell.Children.Add(status);
        var dockRegion = session.Interaction.Wrap(InteractionBlocks.WorkbenchScope, dock);
        shell.Children.Add(dockRegion);
        return shell;
    }

    internal MenuItem FocusMenu { get; }
    internal Button FocusButton { get; }
    internal KeyBinding FocusShortcut { get; }
    internal TextBlock FocusButtonLabel { get; }
    internal TextBlock FocusButtonShortcut { get; }
    internal PathIcon FocusButtonIcon { get; }
    internal CommandPresentation CommandPresentation { get; private set; }

    internal void ShowAttachmentPaths(string message)
    {
        var label = new TextBox { Text = message, IsReadOnly = true, BorderThickness = new Thickness(0), MaxHeight = 64, TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(label, Avalonia.Controls.Dock.Bottom);
        _desktopSurface.Children.Insert(2, label);
    }
}
