using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Package.Agent.Shared.Importing;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Package.Agent.Skills.Runtime;
using Sunder.Package.Agent.Skills.Services;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Skills.PackageViews;

public sealed partial class SkillSettingsViewModel : ObservableObject,
    IPackageViewNavigationPreparationTarget,
    IDisposable
{
    private static readonly TimeSpan SuccessStatusDisplayDuration = TimeSpan.FromSeconds(3);
    private const string ListRefreshChannel = "skills-list";
    private const string MutationChannel = "skills-mutation";

    private readonly ISkillManagementGateway _gateway;
    private readonly IOwnerStreamAvailability? _ownerAvailability;
    private readonly TimedStatusController _successStatus;
    private readonly IPresentationDispatcher _uiDispatcher;
    private readonly PresentationTaskScope _tasks;
    private readonly object _publicationGate = new();
    private readonly LatestRequestCoordinator _requests = new();
    private readonly KeyedAdaptiveListDetailState<string, InstalledSkillItemViewModel> _listDetail;
    private readonly SerializedRefreshLoop _runtimeRefresh;
    private readonly Lazy<Task> _initialization;
    private bool _disposed;

    internal static IReadOnlyCollection<string> OwnedConfigurationKeys { get; } = [];

    internal SkillSettingsViewModel(
        ISkillManagementGateway gateway,
        TimeProvider? timeProvider = null,
        IPresentationDispatcher? uiDispatcher = null)
    {
        _gateway = gateway;
        _ownerAvailability = gateway as IOwnerStreamAvailability;
        _uiDispatcher = uiDispatcher ?? PresentationDispatcher.Capture();
        _successStatus = new TimedStatusController(timeProvider, _uiDispatcher);
        _tasks = new PresentationTaskScope((exception, token) => _uiDispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                SetStatus(exception.Message, SkillStatusKind.Error);
            }
        }, token), _uiDispatcher.ShutdownToken);
        _listDetail = new KeyedAdaptiveListDetailState<string, InstalledSkillItemViewModel>(
            Skills,
            static skill => skill.SkillId,
            static (current, incoming) => current.Apply(incoming),
            StringComparer.OrdinalIgnoreCase);
        _listDetail.PropertyChanged += OnListDetailPropertyChanged;
        _runtimeRefresh = new SerializedRefreshLoop(
            RefreshListAsync,
            exception => RunOnUiThread(() => SetStatus(exception.Message, SkillStatusKind.Error)));
        _gateway.SkillsChanged += OnSkillsChanged;
        IsRuntimeAvailable = _ownerAvailability?.IsOwnerStreamAvailable ?? true;
        if (_ownerAvailability is not null)
        {
            _ownerAvailability.OwnerStreamAvailabilityChanged += OnOwnerStreamAvailabilityChanged;
        }
        _initialization = new(InitializeCoreAsync);
    }

    public ObservableCollection<InstalledSkillItemViewModel> Skills { get; } = [];

    public bool HasSelectedSkill => SelectedSkill is not null;

    public string DetailTitle => HasSelectedSkill ? "Skill Details" : "Install Skill";

    public string DetailDescription => HasSelectedSkill
        ? "Installed skill metadata is read-only."
        : ImportPrompt;

#if SUNDER_BROWSER
    private const string ImportPrompt = "Import a skill from GitHub or choose a file on this device.";
    public string CommonFoldersLabel => "Import Host Folders";
    public string LocalSourceLabel => "This device";
    public string LocalSourceHelp => "Send SKILL.md (up to 1 MiB) or a ZIP with skill folders (up to 8 MiB) to the Host for review.";
    public string LocalActionLabel => "Choose File";
#else
    private const string ImportPrompt = "Import a skill from GitHub or select a local skill folder.";
    public string CommonFoldersLabel => "Import Common Folders";
    public string LocalSourceLabel => "Local folder";
    public string LocalSourceHelp => "Choose a folder containing SKILL.md.";
    public string LocalActionLabel => "Import Local Folder";
#endif

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReviewing))]
    private ImportReview? _review;

    public bool IsReviewing => Review is not null;

    public bool IsLocalSource
    {
        get => !IsGitHubSource;
        set => IsGitHubSource = !value;
    }

    public bool IsListActive => _listDetail.IsList;

    public bool ShowWideLayout => _listDetail.Layout == AdaptiveListDetailLayout.Wide;

    public bool ShowCompactList => IsCompactLayout && IsListActive;

    public bool ShowCompactDetail => IsCompactLayout && IsDetailActive;

    public bool ShowListPane => ShowWideLayout || ShowCompactList;

    public bool ShowDetailPane => ShowWideLayout || ShowCompactDetail;

    public InstalledSkillItemViewModel? SelectedSkill
    {
        get => _listDetail.SelectedItem;
        set
        {
            if (value is null)
            {
                ShowListFromUserIntent();
            }
            else
            {
                ShowExistingFromUserIntent(value);
            }
        }
    }

    public bool IsCompactLayout
    {
        get => _listDetail.Layout == AdaptiveListDetailLayout.Compact;
        set => _listDetail.SetLayout(value
            ? AdaptiveListDetailLayout.Compact
            : AdaptiveListDetailLayout.Wide);
    }

    public bool IsDetailActive
    {
        get => !_listDetail.IsList;
        set
        {
            if (!value)
            {
                ShowListFromUserIntent();
            }
            else if (SelectedSkill is { } selected)
            {
                ShowExistingFromUserIntent(selected);
            }
            else
            {
                BeginUserIntent();
                _listDetail.ShowNewDetail();
            }
        }
    }

    internal AdaptiveListDetailRoute Route => _listDetail.Route;

    internal AdaptiveListDetailLayout Layout => _listDetail.Layout;

    internal AdaptiveDetailPhase DetailPhase => _listDetail.DetailPhase;

    internal long IntentRevision => _listDetail.IntentRevision;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalSource))]
    private bool _isGitHubSource = true;

    [ObservableProperty]
    private string _githubUrl = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusSuccess))]
    [NotifyPropertyChangedFor(nameof(IsStatusWarning))]
    [NotifyPropertyChangedFor(nameof(IsStatusError))]
    private SkillStatusKind _statusKind = SkillStatusKind.None;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isRuntimeAvailable;

    public bool IsStatusSuccess => StatusKind == SkillStatusKind.Success;

    public bool IsStatusWarning => StatusKind == SkillStatusKind.Warning;

    public bool IsStatusError => StatusKind == SkillStatusKind.Error;

    public Task InitializeAsync() => _initialization.Value;

    public async ValueTask<bool> PrepareNavigationAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await InitializeAsync().WaitAsync(cancellationToken);
        return true;
    }

    public ValueTask OnNavigationPresentedAsync(
        PackageViewNavigationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    internal Task RuntimeRefreshIdle => _runtimeRefresh.WhenIdle;

    internal bool IsDisposed => _disposed;

    partial void OnIsBusyChanged(bool value)
        => DeleteSelectedSkillCommand.NotifyCanExecuteChanged();

    partial void OnIsGitHubSourceChanged(bool value)
    {
        if (!_disposed) BeginUserIntent();
    }

    [RelayCommand]
    private async Task ImportGitHubAsync()
    {
        if (string.IsNullOrWhiteSpace(GithubUrl))
        {
            SetStatus("Enter a GitHub skill folder URL.", SkillStatusKind.Warning);
            return;
        }

        await ScanAsync(async token => await _gateway.PreviewGitHubAsync(GithubUrl.Trim(), token));
    }

    public Task ImportLocalFolderAsync(string folderPath)
        => ScanAsync(async token => await _gateway.PreviewLocalAsync(folderPath, token));

    internal Task ImportFileAsync(Func<Task<IReadOnlyList<IStorageFile>>> pick, CancellationToken lifetime)
        => ScanAsync(async token =>
        {
            token.ThrowIfCancellationRequested();
            var files = await pick();
            try
            {
                token.ThrowIfCancellationRequested();
                if (files.Count == 0) return null;
                if (files.Count != 1) throw new InvalidDataException("Select one skill file.");
                await using var stream = await files[0].OpenReadAsync();
                token.ThrowIfCancellationRequested();
                return await _gateway.PreviewFileAsync(files[0].Name, stream, token);
            }
            finally
            {
                foreach (var file in files) file.Dispose();
            }
        }, lifetime: lifetime);

    [RelayCommand]
    private Task ImportCommonSkillFoldersAsync()
        => ScanAsync(async token => await _gateway.PreviewCommonAsync(token), stayOnOverview: true);

    [RelayCommand(CanExecute = nameof(CanDeleteSelectedSkill))]
    private async Task DeleteSelectedSkillAsync()
    {
        var selected = SelectedSkill;
        if (selected is null)
        {
            return;
        }

        var intentRevision = IntentRevision;
        var mutation = _requests.Begin(MutationChannel);
        IsBusy = true;
        try
        {
            var displayName = selected.DisplayName;
            var deletedSkillId = selected.SkillId;
            await _gateway.DeleteAsync(deletedSkillId, mutation.CancellationToken);
            await PublishOnUiThreadAsync(() =>
            {
                if (_disposed || !_requests.IsCurrent(mutation)
                    || intentRevision != IntentRevision)
                {
                    return;
                }

                // Delete and streamed refreshes reconcile the same collection.
                // Use their common dispatcher/publication gate even without a UI.
                DiscardPendingSkillRefresh();
                if (IsCompactLayout)
                {
                    _listDetail.ShowList();
                    ClearStatus();
                }
                else
                {
                    SetStatus($"Deleted skill '{displayName}'.", SkillStatusKind.Success, autoClear: true);
                }

                _listDetail.Reconcile(
                    Skills.Where(skill => !string.Equals(
                        skill.SkillId,
                        deletedSkillId,
                        StringComparison.OrdinalIgnoreCase)).ToArray());
                _tasks.Run(_ => _runtimeRefresh.MarkDirty());
            }, mutation.CancellationToken);
        }
        catch (OperationCanceledException) when (mutation.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_requests.IsCurrent(mutation))
            {
                SetStatus(ex.Message, SkillStatusKind.Error);
            }
        }
        finally
        {
            if (_requests.Complete(mutation))
            {
                IsBusy = false;
            }
        }
    }

    private bool CanDeleteSelectedSkill() => SelectedSkill is not null && !IsBusy;

    [RelayCommand]
    private void BackToSkillList()
    {
        ShowListFromUserIntent();
        if (IsCompactLayout)
        {
            ClearStatus();
        }
    }

    [RelayCommand]
    private void NewSkill()
    {
        BeginUserIntent();
        _listDetail.ShowNewDetail();
        SetStatus(ImportPrompt, SkillStatusKind.Warning);
    }

    [RelayCommand]
    private void OpenSkillDetail(InstalledSkillItemViewModel? skill)
    {
        if (skill is not null)
        {
            ActivateSkill(skill);
            return;
        }

        BeginUserIntent();
        _listDetail.ShowNewDetail();
    }

    public void ActivateSkill(InstalledSkillItemViewModel skill)
    {
        ShowExistingFromUserIntent(skill);
    }

    private async Task ScanAsync(Func<CancellationToken, Task<ImportPreview?>> scan, bool stayOnOverview = false,
        CancellationToken lifetime = default)
    {
        if (_disposed) return;
        BeginUserIntent();
        var intent = stayOnOverview ? _listDetail.ShowList() : _listDetail.ShowNewDetail();
        var request = _requests.Begin(MutationChannel, lifetime);
        IsBusy = true;
        if (stayOnOverview) SetStatus("Scanning common skill folders…", SkillStatusKind.None);
        else ClearStatus();
        ImportPreview? preview = null;
        try
        {
            preview = await scan(request.CancellationToken);
            if (preview is null) return;
            await PublishOnUiThreadAsync(() =>
            {
                if (_disposed || !_requests.IsCurrent(request) || intent != IntentRevision) return;
                if (preview.Items.Count == 0)
                {
                    SetStatus("No skill folders were found to import.", SkillStatusKind.Warning);
                    return;
                }
                ClearStatus();
                Review = new("Review skills", preview,
                    (id, indexes) => ApplyAsync(id, indexes, intent, stayOnOverview),
                    id => _gateway.DiscardImportAsync(id), () => Review = null);
                preview = null;
            }, request.CancellationToken);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (!AgentServiceExceptionPolicy.IsFatal(ex))
        {
            if (!_disposed && _requests.IsCurrent(request)) SetStatus(ex.Message, SkillStatusKind.Error);
        }
        finally
        {
            if (_requests.Complete(request) && !_disposed) IsBusy = false;
            if (preview is { Items.Count: > 0 })
                await ImportReview.DiscardAsync(id => _gateway.DiscardImportAsync(id), preview.Id);
        }
    }

    private async Task ApplyAsync(Guid id, IReadOnlyList<int> indexes, long intentRevision, bool stayOnOverview)
    {
        if (_disposed || intentRevision != IntentRevision)
        {
            await ImportReview.DiscardAsync(key => _gateway.DiscardImportAsync(key), id);
            return;
        }
        var mutation = _requests.Begin(MutationChannel);
        var applied = false;
        IsBusy = true;
        try
        {
            var imported = await _gateway.ApplyImportAsync(id, indexes, mutation.CancellationToken);
            applied = true;
            if (_disposed || !_requests.IsCurrent(mutation)) return;
            if (imported.Count == 0) throw new InvalidDataException("No selected skills were imported.");
            DiscardPendingSkillRefresh();
            var snapshot = await _gateway.ListAsync(mutation.CancellationToken);
            await PublishOnUiThreadAsync(() =>
            {
                if (!_requests.IsCurrent(mutation))
                {
                    return;
                }

                _listDetail.Reconcile(snapshot.Select(static skill =>
                    new InstalledSkillItemViewModel(skill, skill.RelativeRootPath)).ToArray());
                var createdDetailShown = !stayOnOverview && _listDetail.TryShowCreatedDetail(
                    imported[0].SkillId,
                    intentRevision);
                if (stayOnOverview)
                {
                    SetStatus($"Imported {imported.Count} skill(s) from common folders.", SkillStatusKind.Success, autoClear: true);
                }
                else if (IsCompactLayout)
                {
                    _listDetail.ShowList();
                    ClearStatus();
                }
                else if (createdDetailShown)
                {
                    MarkCurrentDetailReady();
                    SetStatus(
                        imported.Count == 1 ? "Imported skill." : $"Imported {imported.Count} skills.",
                        SkillStatusKind.Success,
                        autoClear: true);
                }
            }, mutation.CancellationToken);
        }
        catch (OperationCanceledException) when (mutation.CancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed && _requests.IsCurrent(mutation))
            {
                SetStatus(ex.Message, SkillStatusKind.Error);
            }
        }
        finally
        {
            if (_requests.Complete(mutation) && !_disposed)
            {
                IsBusy = false;
            }
            if (!applied) await ImportReview.DiscardAsync(key => _gateway.DiscardImportAsync(key), id);
        }
    }

    private async Task RefreshListAsync(CancellationToken cancellationToken)
    {
        if (_disposed) return;
        var request = _requests.Begin(ListRefreshChannel, cancellationToken);
        try
        {
            IReadOnlyList<InstalledSkillRecord> skills;
            try
            {
                skills = await _gateway.ListAsync(request.CancellationToken);
            }
            catch (Exception exception) when (!PresentationExceptionPolicy.IsFatal(exception))
            {
                await PublishOnUiThreadAsync(() =>
                {
                    if (_requests.IsCurrent(request)) SetStatus(exception.Message, SkillStatusKind.Error);
                }, request.CancellationToken);
                return;
            }
            await PublishOnUiThreadAsync(() =>
            {
                if (_requests.IsCurrent(request))
                {
                    _listDetail.Reconcile(skills.Select(static skill =>
                        new InstalledSkillItemViewModel(skill, skill.RelativeRootPath)).ToArray());
                }
            }, request.CancellationToken);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _requests.Complete(request);
        }
    }

    private async Task InitializeCoreAsync()
    {
        await RefreshListAsync(CancellationToken.None);
        // The initial stream notification can supersede the first snapshot.
        // Navigation must see the replacement list or its published error.
        await _runtimeRefresh.WhenIdle;
    }

    private void OnSkillsChanged()
        => _tasks.Run(_ => _runtimeRefresh.MarkDirty());

    private void OnOwnerStreamAvailabilityChanged(bool available)
        => RunOnUiThread(() => IsRuntimeAvailable = available);

    private void DiscardPendingSkillRefresh()
    {
        _runtimeRefresh.DiscardPending();
        _requests.Invalidate(ListRefreshChannel);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ = Review?.CancelAsync();
        _gateway.SkillsChanged -= OnSkillsChanged;
        if (_ownerAvailability is not null)
        {
            _ownerAvailability.OwnerStreamAvailabilityChanged -= OnOwnerStreamAvailabilityChanged;
        }
        _listDetail.PropertyChanged -= OnListDetailPropertyChanged;
        IsBusy = false;
        _runtimeRefresh.Dispose();
        _listDetail.Dispose();
        _requests.Dispose();
        _successStatus.Dispose();
        _tasks.Dispose();
    }

    private void ClearStatus()
        => SetStatus(string.Empty, SkillStatusKind.None);

    private void SetStatus(string message, SkillStatusKind kind, bool autoClear = false)
    {
        _successStatus.Cancel();
        StatusKind = string.IsNullOrWhiteSpace(message) ? SkillStatusKind.None : kind;
        StatusText = message;
        if (autoClear && StatusKind == SkillStatusKind.Success)
        {
            _tasks.Run(_ => _successStatus.ScheduleAsync(
                SuccessStatusDisplayDuration,
                () => RunOnUiThread(() =>
                {
                    if (StatusKind == SkillStatusKind.Success
                        && string.Equals(StatusText, message, StringComparison.Ordinal))
                    {
                        ClearStatus();
                    }
                })));
        }
    }

    private void BeginUserIntent()
    {
        _ = Review?.CancelAsync();
        _requests.Invalidate(MutationChannel);
        IsBusy = false;
    }

    private void ShowListFromUserIntent()
    {
        BeginUserIntent();
        _listDetail.ShowList();
    }

    private void ShowExistingFromUserIntent(InstalledSkillItemViewModel skill)
    {
        BeginUserIntent();
        _listDetail.ShowExistingDetail(skill);
        MarkCurrentDetailReady();
    }

    private void MarkCurrentDetailReady()
    {
        if (_listDetail.IsExistingDetail && _listDetail.DetailPhase == AdaptiveDetailPhase.None)
        {
            var ticket = _listDetail.BeginDetailLoad();
            _listDetail.TrySetDetailReady(ticket);
        }
    }

    private void OnListDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KeyedAdaptiveListDetailState<string, InstalledSkillItemViewModel>.SelectedItem))
        {
            OnPropertyChanged(nameof(SelectedSkill));
            OnPropertyChanged(nameof(HasSelectedSkill));
            OnPropertyChanged(nameof(DetailTitle));
            OnPropertyChanged(nameof(DetailDescription));
            DeleteSelectedSkillCommand.NotifyCanExecuteChanged();
            MarkCurrentDetailReady();
        }

        OnPropertyChanged(nameof(IsListActive));
        OnPropertyChanged(nameof(IsDetailActive));
        OnPropertyChanged(nameof(IsCompactLayout));
        OnPropertyChanged(nameof(ShowWideLayout));
        OnPropertyChanged(nameof(ShowCompactList));
        OnPropertyChanged(nameof(ShowCompactDetail));
        OnPropertyChanged(nameof(ShowListPane));
        OnPropertyChanged(nameof(ShowDetailPane));
    }

    private void RunOnUiThread(Action action)
    {
        if (_uiDispatcher.CheckAccess())
        {
            action();
            return;
        }

        _tasks.Run(_ => _uiDispatcher.InvokeAsync(action));
    }

    private Task PublishOnUiThreadAsync(Action action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _uiDispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_publicationGate)
            {
                action();
            }
        });
    }
}

public enum SkillStatusKind
{
    None = 0,
    Success,
    Warning,
    Error,
}

public sealed class InstalledSkillItemViewModel : ObservableObject
{
    private string _displayName = string.Empty;
    private string _description = string.Empty;
    private string _version = string.Empty;
    private string _author = string.Empty;
    private string _source = string.Empty;
    private string _resolvedCommitSha = string.Empty;
    private string _rootPath = string.Empty;
    private string _metadataText = string.Empty;
    private string _warningsText = string.Empty;

    public InstalledSkillItemViewModel(InstalledSkillRecord skill, string rootPath)
    {
        SkillId = skill.SkillId;
        Apply(skill, rootPath);
    }

    internal void Apply(InstalledSkillItemViewModel incoming)
    {
        if (!string.Equals(SkillId, incoming.SkillId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Cannot reconcile skill rows with different keys.");
        }

        DisplayName = incoming.DisplayName;
        Description = incoming.Description;
        Version = incoming.Version;
        Author = incoming.Author;
        Source = incoming.Source;
        ResolvedCommitSha = incoming.ResolvedCommitSha;
        RootPath = incoming.RootPath;
        MetadataText = incoming.MetadataText;
        WarningsText = incoming.WarningsText;
    }

    private void Apply(InstalledSkillRecord skill, string rootPath)
    {
        DisplayName = string.IsNullOrWhiteSpace(skill.Name) ? skill.SkillId : skill.Name.Trim();
        Description = skill.Description ?? string.Empty;
        Version = skill.Version ?? string.Empty;
        Author = skill.Author ?? string.Empty;
        Source = skill.SourceKind switch
        {
            "github" => string.IsNullOrWhiteSpace(skill.SourceUri) ? "GitHub" : skill.SourceUri,
            "local" => "Local import",
            _ => skill.SourceKind,
        };
        ResolvedCommitSha = skill.ResolvedCommitSha ?? string.Empty;
        RootPath = rootPath;
        MetadataText = skill.Metadata.Count == 0
            ? "No additional metadata."
            : string.Join(Environment.NewLine, skill.Metadata.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => $"{pair.Key}: {pair.Value}"));
        WarningsText = string.Join(Environment.NewLine, skill.Warnings);
    }

    public string SkillId { get; }

    public string DisplayName
    {
        get => _displayName;
        private set => SetProperty(ref _displayName, value);
    }

    public string Description
    {
        get => _description;
        private set => SetProperty(ref _description, value);
    }

    public string Version
    {
        get => _version;
        private set => SetProperty(ref _version, value);
    }

    public string Author
    {
        get => _author;
        private set => SetProperty(ref _author, value);
    }

    public string Source
    {
        get => _source;
        private set => SetProperty(ref _source, value);
    }

    public string ResolvedCommitSha
    {
        get => _resolvedCommitSha;
        private set => SetProperty(ref _resolvedCommitSha, value);
    }

    public string RootPath
    {
        get => _rootPath;
        private set => SetProperty(ref _rootPath, value);
    }

    public string MetadataText
    {
        get => _metadataText;
        private set => SetProperty(ref _metadataText, value);
    }

    public string WarningsText
    {
        get => _warningsText;
        private set => SetProperty(ref _warningsText, value);
    }
}
