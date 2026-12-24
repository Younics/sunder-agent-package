using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Shared.PackageViews;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.HistorySearch;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;

namespace Sunder.Package.Agent.PackageViews;

[Sunder.Sdk.Packaging.SunderPackageView("younics.ai.agent.chat", "Agent Chat",
    IconPath = "Assets/chat-icon.png", DefaultPlacement = PackageViewPlacement.Middle)]
public partial class AgentChatView : UserControl,
    IDisposable,
    IPackageViewNavigationTarget,
    IPackageViewNavigationPreparationTarget
{
    private const double WideHeaderMinimumWidth = 520;
    private const double WorkspacePathChipTextFontSize = 11;
    private const double WorkspacePathChipSpacing = 6;
    private const double WorkspacePathOverflowSpacing = 8;
    private const double WorkspacePathChipChromeWidth = 36;
    private const double WorkspacePathOverflowChromeWidth = 18;
    private static readonly FontFamily WorkspacePathChipFontFamily = new("Menlo,Consolas,monospace");
    private static readonly PresentationOperation ComposerSendOperation = new(
        "agent-chat.composer-send",
        "The message could not be sent. Agent Chat reconciled the composer and session state.");
    private static readonly PresentationOperation ComposerPasteOperation = new(
        "agent-chat.composer-paste",
        "The clipboard content could not be added to the message.");
    private static readonly PresentationOperation ComposerDropOperation = new(
        "agent-chat.composer-drop",
        "The dropped files could not be added to the message.");
    private static readonly FilePickerFileType SupportedAttachmentFileType = new("Supported attachments")
    {
        Patterns =
        [
            "*.txt", "*.md", "*.json", "*.jsonl", "*.toml", "*.yaml", "*.yml", "*.xml", "*.csv", "*.log", "*.env",
            "*.cs", "*.js", "*.jsx", "*.ts", "*.tsx", "*.py", "*.go", "*.rs", "*.java", "*.c", "*.h", "*.cpp", "*.cc", "*.rb", "*.php", "*.swift", "*.sh", "*.sql", "*.html", "*.css", "*.diff", "*.patch",
            "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp", "*.svg", "*.pdf",
            "*.mp3", "*.m4a", "*.wav", "*.ogg", "*.opus", "*.aac",
            "*.mp4", "*.mov", "*.webm", "*.mpeg", "*.mpg", "*.avi"
        ],
    };

    private AgentChatViewModel? _viewModel;
    private MenuFlyout? _agentPicker;
    private readonly TranscriptViewBehavior _transcriptBehavior;
    private readonly InlineRenameFocusCoordinator<AgentSessionListItemViewModel> _renameFocus;
    private readonly PresentationTaskScope _tasks;
    private PresentationOperationObserver _operations;
    private readonly AdaptiveEditorStateCache<AgentChatEditorState> _editorStateCache = new();
    private readonly Dictionary<string, double> _workspacePathTextWidths = new(StringComparer.Ordinal);
    private readonly object _workspacePathLayoutSyncRoot = new();
    private IPackageNotificationService _notificationService = NullPackageNotificationService.Instance;
    private CancellationTokenSource? _navigationCancellation;
    private CancellationTokenSource? _toolExpansionCancellation;
    private PreparedAgentHistoryNavigation? _preparedHistoryNavigation;
    private int _navigationGeneration;
    private bool _workspacePathLayoutQueued;
    private bool _workspacePathLayoutDirty;
    private bool _headerLayoutInitialized;
    private bool _usesWideLayout;
    private bool _lastComposerExpanded;
    private bool _disposed;

    private void TranscriptLink_OnClick(object? sender, LiveMarkdown.Avalonia.LinkClickedEventArgs e)
    {
        if (e.Handled || e.HRef is not { IsAbsoluteUri: true, Scheme: "http" or "https" } link) return;
        e.Handled = true;
        if (link.UserInfo.Length != 0 || _viewModel is not { } model) return;
        var launcher = TopLevel.GetTopLevel(this)?.Launcher;
        _tasks.Run(async token =>
        {
            if (!await model.OpenBrowserLinkAsync(link, token) && !token.IsCancellationRequested && launcher is not null)
                await launcher.LaunchUriAsync(link);
        });
    }

    public AgentChatView()
    {
        _tasks = new PresentationTaskScope(PresentationTaskScope.IgnoreExpectedFailure, PresentationDispatcher.Capture().ShutdownToken);
        _operations = PresentationOperationObserver.CreateUnreported("Agent Chat view");
        InitializeComponent();
        ConfigureComposerDropTarget(ExpandedComposerDropTarget);
        ConfigureComposerDropTarget(ExpandedComposerTextBox);
        ConfigureComposerDropTarget(CollapsedComposerDropTarget);
        ConfigureComposerDropTarget(CollapsedComposerTextBox);
        ConfigureComposerKeyHandler(ExpandedComposerTextBox);
        ConfigureComposerKeyHandler(CollapsedComposerTextBox);
        _transcriptBehavior = new TranscriptViewBehavior(
            this,
            TranscriptScrollViewer,
            TranscriptItemsControl,
            JumpToLatestTranscriptButton,
            () => ViewModel?.CanLoadOlderTranscriptRows == true,
            (anchor, cancellationToken) => ViewModel?.LoadOlderTranscriptRowsAsync(anchor, cancellationToken)
                                           ?? Task.FromResult(false),
            () => ViewModel?.CanLoadNewerTranscriptRows == true,
            (anchor, cancellationToken) => ViewModel?.LoadNewerTranscriptRowsAsync(
                                                anchor,
                                                cancellationToken,
                                                resumeFollowingWhenCaughtUp: false)
                                            ?? Task.FromResult(false),
            () => ViewModel?.HasNewerTranscriptRows == true,
            () => ViewModel?.IsTranscriptFollowingLatest != false,
            () => ViewModel?.IsTranscriptLoading == true,
            () => ViewModel?.Messages.Count > 0,
            () => ViewModel is { ShowSetupInstructions: false },
            () => ViewModel?.DetachTranscriptFromLatest() == true,
            () => ViewModel?.ResumeTranscriptFollowingLatestIfCaughtUp() == true,
            isVisible => ViewModel?.SetTranscriptJumpToLatestVisible(isVisible),
            anchor => ViewModel?.SetTranscriptViewportAnchor(anchor),
            () => ViewModel?.TranscriptViewportAnchor,
            exception => ViewModel?.ReportTranscriptPagingFailure(exception),
            enumerateRealizedAnchors: EnumerateRealizedTranscriptAnchors,
            realizeAnchorVisual: RealizeTranscriptAnchor,
            realizePreservedAnchorVisual: RealizePreservedTranscriptAnchor,
            resolvePreservedAnchorKey: key => ViewModel?.ResolveVisibleTranscriptAnchor(key) ?? key,
            realizeTailVisual: RealizeTranscriptTailSentinel,
            presentationStateChanged: isActive => ViewModel?.SetTranscriptPresentationActive(isActive),
            anchorHost: TranscriptAnchorHost);
        _renameFocus = new InlineRenameFocusCoordinator<AgentSessionListItemViewModel>(
            this,
            session => session.SessionId,
            session => session.IsRenameActive,
            () => HeaderWideLayout.IsVisible ? WideSessionComboBox : NarrowSessionComboBox,
            "session-rename-input");
        Loaded += OnLoaded;
        SizeChanged += OnSizeChanged;
    }

    public AgentChatView(
        IAgentProfileGateway profileService,
        IAgentWorkspaceGateway workspaceService,
        IAgentSessionGateway sessionService,
        IAgentPermissionGateway permissionService,
        IAgentRunGateway runCoordinator,
        AgentChatSelectionStateService selectionState,
        AgentToolPresentationService toolPresentationService,
        IAgentExecutionGateway warmupService,
        IPackageShellViewService shellViewService,
        IAgentAttachmentGateway attachmentService,
        IPackageNotificationService notificationService)
        : this()
    {
        AttachRuntimeViewModel(
            profileService,
            workspaceService,
            sessionService,
            permissionService,
            runCoordinator,
            selectionState,
            toolPresentationService,
            warmupService,
            shellViewService,
            attachmentService,
            notificationService,
            PresentationOperationObserver.CreateUnreported("Agent Chat view"),
            PresentationOperationObserver.CreateUnreported("Agent Chat"));
    }

    public AgentChatView(
        IAgentProfileGateway profileService,
        IAgentWorkspaceGateway workspaceService,
        IAgentSessionGateway sessionService,
        IAgentPermissionGateway permissionService,
        IAgentRunGateway runCoordinator,
        AgentChatSelectionStateService selectionState,
        AgentToolPresentationService toolPresentationService,
        IAgentExecutionGateway warmupService,
        IPackageShellViewService shellViewService,
        IAgentAttachmentGateway attachmentService,
        IPackageNotificationService notificationService,
        IPackageContext packageContext,
        IPackageSettingsNavigationService? settingsNavigationService = null)
        : this()
    {
        AttachRuntimeViewModel(
            profileService,
            workspaceService,
            sessionService,
            permissionService,
            runCoordinator,
            selectionState,
            toolPresentationService,
            warmupService,
            shellViewService,
            attachmentService,
            notificationService,
            new PresentationOperationObserver(packageContext, notificationService, "Agent Chat view"),
            new PresentationOperationObserver(packageContext, notificationService, "Agent Chat"),
            settingsNavigationService);
    }

    private void AttachRuntimeViewModel(
        IAgentProfileGateway profileService,
        IAgentWorkspaceGateway workspaceService,
        IAgentSessionGateway sessionService,
        IAgentPermissionGateway permissionService,
        IAgentRunGateway runCoordinator,
        AgentChatSelectionStateService selectionState,
        AgentToolPresentationService toolPresentationService,
        IAgentExecutionGateway warmupService,
        IPackageShellViewService shellViewService,
        IAgentAttachmentGateway attachmentService,
        IPackageNotificationService notificationService,
        PresentationOperationObserver viewOperations,
        PresentationOperationObserver viewModelOperations,
        IPackageSettingsNavigationService? settingsNavigationService = null)
    {
        _notificationService = notificationService;
        _operations.Dispose();
        _operations = viewOperations;
        var viewModel = new AgentChatViewModel(
            profileService,
            workspaceService,
            sessionService,
            permissionService,
            runCoordinator,
            PresentationDispatcher.Capture(),
            selectionState,
            toolPresentationService,
            activityQuietDelay: null,
            warmupService: warmupService,
            shellViewService: shellViewService,
            attachmentService: attachmentService,
            operationObserver: viewModelOperations,
            settingsNavigationService: settingsNavigationService);
        if (sessionService is IAgentTranscriptAnchorGateway transcriptAnchorGateway)
        {
            viewModel.SetTranscriptAnchorGateway(transcriptAnchorGateway);
        }
        AttachViewModel(viewModel);
    }

    internal AgentChatView(AgentChatViewModel viewModel)
        : this()
        => AttachViewModel(viewModel);

    private AgentChatViewModel? ViewModel => _viewModel ?? DataContext as AgentChatViewModel;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _agentPicker?.Hide();
        _navigationCancellation?.Cancel();
        _navigationCancellation?.Dispose();
        _navigationCancellation = null;
        CancelPendingToolExpansion();
        ToolDetailPreparationPortal.Dispose();
        Loaded -= OnLoaded;
        SizeChanged -= OnSizeChanged;
        _transcriptBehavior.Dispose();
        _renameFocus.Dispose();
        _operations.Dispose();
        _tasks.Dispose();
        if (_viewModel is not null)
        {
            _viewModel.TranscriptChanging -= OnTranscriptChanging;
            _viewModel.TranscriptChanged -= OnTranscriptChanged;
            _viewModel.TranscriptTailFollowRequested -= OnTranscriptTailFollowRequested;
            _viewModel.PropertyChanging -= OnViewModelPropertyChanging;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Dispose();
        }

        DataContext = null;
        _viewModel = null;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e) => ApplyHeaderLayout();

    private void AttachViewModel(AgentChatViewModel viewModel)
    {
        _viewModel = viewModel;
        _viewModel.TranscriptChanging += OnTranscriptChanging;
        _viewModel.TranscriptChanged += OnTranscriptChanged;
        _viewModel.TranscriptTailFollowRequested += OnTranscriptTailFollowRequested;
        _viewModel.PropertyChanging += OnViewModelPropertyChanging;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        DataContext = _viewModel;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
        => _transcriptBehavior.MutateViewport(
            () => ApplyHeaderLayout(e.NewSize.Width),
            TranscriptViewportMutationKind.StructuralLayout);

    private void OnViewModelPropertyChanging(object? sender, PropertyChangingEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(AgentChatViewModel.DisplayedSession), StringComparison.Ordinal))
        {
            CancelPendingToolExpansion();
            _pendingToolRefreshHeaders.Clear();
            _transcriptBehavior.OnTranscriptSelectionChanging(_navigationCancellation?.Token ?? default);
        }

        if (string.Equals(e.PropertyName, nameof(AgentChatViewModel.IsComposerExpanded), StringComparison.Ordinal))
        {
            CaptureComposerEditorState(_usesWideLayout, _lastComposerExpanded);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(AgentChatViewModel.WorkspacePathChipLabels), StringComparison.Ordinal))
        {
            QueueWorkspacePathChipLayoutUpdate();
        }
        else if (string.Equals(e.PropertyName, nameof(AgentChatViewModel.IsComposerExpanded), StringComparison.Ordinal))
        {
            _lastComposerExpanded = ViewModel?.IsComposerExpanded == true;
            QueueRestoreComposerEditorState();
        }
    }

    private void CopyTranscriptText_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string content } button || string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        _tasks.Run(_ => CopyTranscriptTextAsync(button, content));
    }

    private async Task CopyTranscriptTextAsync(Button button, string content)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            await PublishClipboardNotificationAsync("Clipboard unavailable", "Sunder could not access the system clipboard.", PackageNotificationSeverity.Warning);
            return;
        }

        try
        {
            await clipboard.SetTextAsync(content);
            var target = button.DataContext is AgentTextTranscriptRowViewModel { IsUser: false }
                ? "response"
                : "message";
            await PublishClipboardNotificationAsync("Copied", $"Copied {target} to clipboard.", PackageNotificationSeverity.Success);
        }
        catch
        {
            await PublishClipboardNotificationAsync("Clipboard unavailable", "Sunder could not write to the system clipboard.", PackageNotificationSeverity.Warning);
        }
    }

    private void JumpToLatestTranscript_OnClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null)
        {
            return;
        }

        if (viewModel.JumpToLatestTranscriptCommand.CanExecute(null))
        {
            viewModel.JumpToLatestTranscriptCommand.Execute(null);
        }
    }

    private void OnTranscriptTailFollowRequested(Guid sessionId)
    {
        if (ViewModel?.DisplayedTranscriptSessionId == sessionId)
        {
            _transcriptBehavior.FollowLatestFromExplicitIntent();
        }
    }

    private void TranscriptMarkdown_OnRendered(object? sender, EventArgs e)
        => _transcriptBehavior.OnRenderedContentChanged(sender as ITranscriptGeometrySource);

    private ValueTask PublishClipboardNotificationAsync(string title, string message, PackageNotificationSeverity severity)
        => _notificationService.PublishAsync(new PackageNotificationRequest(
            title,
            message,
            PackageNotificationDisplayMode.ToastOnly,
            severity));

    private void OnAttachFilesClick(object? sender, RoutedEventArgs e)
        => _operations.Submit(
            new PresentationOperation(
                "agent-chat.pick-attachments",
                "The attachment picker could not be opened."),
            OnAttachFilesAsync);

    private async Task OnAttachFilesAsync(CancellationToken cancellationToken)
    {
        if (_viewModel is null)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null)
        {
            return;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach files",
            AllowMultiple = true,
            FileTypeFilter = [SupportedAttachmentFileType, FilePickerFileTypes.All],
        });
        cancellationToken.ThrowIfCancellationRequested();
        var paths = files
            .Where(file => file.Path.IsFile)
            .Select(file => file.Path.LocalPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();

        await _viewModel.AddAttachmentPathsAsync(paths, cancellationToken);
    }

    private void OnAgentPickerClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not DropDownButton button || ViewModel is not { HasWorkspaceAgents: true } model) return;
        _agentPicker?.Hide();
        var workspace = model.SelectedWorkspace?.WorkspaceId;
        var selected = model.SelectedProfile?.ProfileId;
        var choices = model.Profiles.ToArray();
        if (choices.Any(p => !WorkspaceProfileId.Allows(p.ProfileId, workspace))) return;
        var template = (IDataTemplate)Resources["AgentDropDownItemTemplate"]!;
        var menu = new MenuFlyout();
        AddGroup("Workspace", true);
        AddGroup("Global", false);
        model.PropertyChanged += CloseIfChanged;
        menu.Closed += (_, _) =>
        {
            model.PropertyChanged -= CloseIfChanged;
            if (_agentPicker == menu) _agentPicker = null;
        };
        _agentPicker = menu;
        menu.ShowAt(button);

        void CloseIfChanged(object? sender, PropertyChangedEventArgs args)
        {
            // An ordinary snapshot refresh can replace records without changing the menu.
            if (args.PropertyName == nameof(model.IsComposerExpanded) || workspace != model.SelectedWorkspace?.WorkspaceId
                || args.PropertyName == nameof(model.HasWorkspaceAgents) && (selected != model.SelectedProfile?.ProfileId
                    || !choices.Select(Key).SequenceEqual(model.Profiles.Select(Key))))
                menu.Hide();
        }

        static (string, string) Key(AgentProfileRecord profile) => (profile.ProfileId, profile.DisplayName);

        void AddGroup(string title, bool local)
        {
            var profiles = choices.Where(p => WorkspaceProfileId.IsScoped(p.ProfileId) == local).ToArray();
            if (profiles.Length == 0) return;
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = new TextBlock { Text = title, Classes = { "agent-scope" } },
                IsEnabled = false, Focusable = false, IsHitTestVisible = false, MinWidth = 210
            });
            foreach (var profile in profiles)
            {
                var item = new MenuItem
                {
                    Header = profile, HeaderTemplate = template, MaxWidth = 320, MinHeight = 32
                };
                if (profile.ProfileId == selected) item.Classes.Add("active-agent");
                AutomationProperties.SetName(item, $"{profile.DisplayName}, {title}");
                item.Click += SelectAgent;
                menu.Items.Add(item);
            }
        }

        void SelectAgent(object? sender, RoutedEventArgs args)
        {
            if (!_disposed && sender is MenuItem { Header: AgentProfileRecord agent } && model.SelectedWorkspace?.WorkspaceId == workspace
                && model.Profiles.FirstOrDefault(p => p.ProfileId == agent.ProfileId) is { } current)
                model.SelectedProfile = current;
        }
    }

    private void OnSessionActionsClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button button || button.DataContext is not AgentSessionListItemViewModel session)
        {
            return;
        }

        var viewModel = _viewModel ?? DataContext as AgentChatViewModel;
        if (viewModel is null)
        {
            return;
        }

        var renameItem = new MenuItem { Header = "Rename" };
        var shouldFocusRename = false;
        renameItem.Click += (_, _) =>
        {
            shouldFocusRename = true;
            viewModel.BeginRenameSessionCommand.Execute(session);
        };

        var deleteItem = new MenuItem { Header = "Delete" };
        deleteItem.Click += (_, _) => viewModel.DeleteSessionCommand.Execute(session);

        var stopItem = new MenuItem { Header = "Stop session work", Command = viewModel.StopRunCommand, CommandParameter = session };
        var flyout = new MenuFlyout();
        flyout.Closed += (_, _) =>
        {
            if (!shouldFocusRename || !session.IsRenameActive)
            {
                return;
            }

            _renameFocus.Request(session, reopenDropDown: true);
        };
        flyout.Items.Add(renameItem);
        flyout.Items.Add(stopItem);
        if (viewModel.OpenPackageAccessCommand.CanExecute(session))
            flyout.Items.Add(new MenuItem { Header = "Package access…", Command = viewModel.OpenPackageAccessCommand, CommandParameter = session });
        flyout.Items.Add(deleteItem);
        flyout.ShowAt(button);
    }

    private void OnSessionRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || sender is not TextBox { DataContext: AgentSessionListItemViewModel session })
        {
            return;
        }

        var viewModel = _viewModel ?? DataContext as AgentChatViewModel;
        if (viewModel is null)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            viewModel.SaveSessionRenameCommand.Execute(session);
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            viewModel.CancelSessionRenameCommand.Execute(session);
        }
    }

    private void OnSessionRenameInputInteraction(object? sender, RoutedEventArgs e)
    {
        // Keep clicks and text selection inside the inline editor from selecting the ComboBox row.
        e.Handled = true;
    }

    private void OnSessionRenameTextBoxAttachedToVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e
    )
    {
        QueueFocusInlineSessionRenameTextBoxIfPending(sender as TextBox);
    }

    private void OnSessionRenameTextBoxLayoutUpdated(object? sender, EventArgs e)
    {
        QueueFocusInlineSessionRenameTextBoxIfPending(sender as TextBox);
    }

    private void QueueFocusInlineSessionRenameTextBoxIfPending(TextBox? textBox)
        => _renameFocus.TryFocusAttached(textBox);

    private void ConfigureComposerDropTarget(Control control)
    {
        DragDrop.SetAllowDrop(control, true);
        control.AddHandler(DragDrop.DragEnterEvent, OnComposerDragEnter);
        control.AddHandler(DragDrop.DragOverEvent, OnComposerDragOver);
        control.AddHandler(DragDrop.DragLeaveEvent, OnComposerDragLeave);
        control.AddHandler(DragDrop.DropEvent, OnComposerDrop);
    }

    private void ConfigureComposerKeyHandler(TextBox textBox)
    {
        textBox.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || sender is not TextBox textBox)
        {
            return;
        }

        if (IsPasteShortcut(e))
        {
            e.Handled = true;
            _operations.Submit(
                ComposerPasteOperation,
                cancellationToken => PasteClipboardContentAsync(textBox, cancellationToken));
            return;
        }

        if (e.Key == Key.Escape && _viewModel?.IsRollbackPending == true)
        {
            e.Handled = true;
            if (_viewModel.CancelRollbackCommand.CanExecute(null))
            {
                _viewModel.CancelRollbackCommand.Execute(null);
            }

            return;
        }

        if (IsSendShortcut(e) && _viewModel?.IsSendOnEnterEnabled == true)
        {
            e.Handled = true;
            if (_viewModel.SendMessageCommand.CanExecute(null))
            {
                SubmitComposerSend();
            }
        }
    }

    private void SubmitComposerSend()
    {
        var viewModel = _viewModel;
        if (viewModel is null || !viewModel.SendMessageCommand.CanExecute(null))
        {
            return;
        }

        _operations.Submit(
            ComposerSendOperation,
            cancellationToken => viewModel.SendMessageCommand.ExecuteAsync(null).WaitAsync(cancellationToken));
    }

    private async Task PasteClipboardContentAsync(TextBox textBox, CancellationToken cancellationToken)
    {
        var paths = await TryGetClipboardFilePathsAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (paths.Length > 0)
        {
            await AddAttachmentPathsAsync(paths, cancellationToken);
            return;
        }

        var bitmapUpload = await TryGetClipboardBitmapUploadAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (bitmapUpload is not null)
        {
            if (_viewModel is not null)
            {
                await _viewModel.AddAttachmentUploadsAsync([bitmapUpload]).WaitAsync(cancellationToken);
            }

            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        textBox.Paste();
    }

    internal void SubmitPastedAttachmentPaths(IReadOnlyList<string> paths)
        => _operations.Submit(
            ComposerPasteOperation,
            cancellationToken => AddAttachmentPathsAsync(paths, cancellationToken));

    private async Task<string[]> TryGetClipboardFilePathsAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return [];
        }

        IReadOnlyList<IStorageItem>? storageItems;
        try
        {
            storageItems = await clipboard.TryGetFilesAsync();
        }
        catch
        {
            return [];
        }

        if (storageItems is null || storageItems.Count == 0)
        {
            return [];
        }

        try
        {
            return storageItems
                .OfType<IStorageFile>()
                .Where(file => file.Path.IsFile)
                .Select(file => file.Path.LocalPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToArray();
        }
        finally
        {
            foreach (var item in storageItems)
            {
                item.Dispose();
            }
        }
    }

    private async Task<AgentAttachmentUploadRequest?> TryGetClipboardBitmapUploadAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return null;
        }

        Bitmap? bitmap;
        try
        {
            bitmap = await clipboard.TryGetBitmapAsync();
        }
        catch
        {
            return null;
        }

        if (bitmap is null)
        {
            return null;
        }

        using (bitmap)
        using (var stream = new MemoryStream())
        {
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            return new AgentAttachmentUploadRequest(CreateClipboardImageFileName(), "image/png", stream.ToArray());
        }
    }

    private static string CreateClipboardImageFileName()
        => $"clipboard-image-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.png";

    private static bool IsPasteShortcut(KeyEventArgs e)
        => e.Key == Key.V
           && (e.KeyModifiers.HasFlag(KeyModifiers.Control)
               || e.KeyModifiers.HasFlag(KeyModifiers.Meta));

    private static bool IsSendShortcut(KeyEventArgs e)
        => e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None;

    private void OnComposerDragEnter(object? sender, DragEventArgs e)
        => UpdateComposerDragState(e);

    private void OnComposerDragOver(object? sender, DragEventArgs e)
        => UpdateComposerDragState(e);

    private void OnComposerDragLeave(object? sender, DragEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.IsComposerDropTargetActive = false;
        }
    }

    private void OnComposerDrop(object? sender, DragEventArgs e)
    {
        var paths = GetDroppedFilePaths(e);
        e.DragEffects = paths.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (_viewModel is null)
        {
            return;
        }

        _viewModel.IsComposerDropTargetActive = false;
        if (paths.Length == 0 || !_viewModel.IsSelectedSessionRunInactive)
        {
            return;
        }

        SubmitDroppedAttachmentPaths(paths);
    }

    internal void SubmitDroppedAttachmentPaths(IReadOnlyList<string> paths)
        => _operations.Submit(
            ComposerDropOperation,
            cancellationToken => AddAttachmentPathsAsync(paths, cancellationToken));

    private Task AddAttachmentPathsAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var viewModel = _viewModel;
        return viewModel is null
            ? Task.CompletedTask
            : viewModel.AddAttachmentPathsAsync(paths, cancellationToken);
    }

    private void UpdateComposerDragState(DragEventArgs e)
    {
        var canDrop = _viewModel?.IsSelectedSessionRunInactive == true && GetDroppedFilePaths(e).Length > 0;
        if (_viewModel is not null)
        {
            _viewModel.IsComposerDropTargetActive = canDrop;
        }

        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private static string[] GetDroppedFilePaths(DragEventArgs e)
        => e.DataTransfer.TryGetFiles()?
            .OfType<IStorageFile>()
            .Where(file => file.Path.IsFile)
            .Select(file => file.Path.LocalPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray()
            ?? [];

    private void OnTranscriptChanged() => _transcriptBehavior.OnTranscriptChanged();

    private void OnTranscriptChanging(bool isPageApplication)
    {
        // Streaming/Thinking and keyed page updates do not retire this tool.
        // Exact row/revision currentness, navigation and disposal own cancellation.
        _transcriptBehavior.OnTranscriptChanging(isPageApplication);
    }

}
