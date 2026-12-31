extern alias SkillsApp;

using System.Reflection;
using Avalonia.Platform.Storage;
using SkillsApp::Sunder.Package.Agent.Skills.PackageViews;
using SkillsApp::Sunder.Package.Agent.Skills.Runtime;
using SkillsApp::Sunder.Package.Agent.Skills.Services;
using SkillsApp::Sunder.Package.Agent.Shared.Presentation;
using SkillsApp::Sunder.Package.Agent.Shared.Importing;
using Xunit;
using Xunit.Abstractions;

namespace Sunder.Package.Agent.Tests;

public sealed class SkillSettingsRaceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task FilePickerDismissalAndLateResultsCannotReplaceANewerReview()
    {
        var gateway = new CommonImportGateway();
        using var model = new SkillSettingsViewModel(gateway) { IsCompactLayout = true, IsLocalSource = true };
        await model.InitializeAsync();
        await model.ImportFileAsync(() => Task.FromResult<IReadOnlyList<IStorageFile>>([]), default);
        Assert.False(model.IsBusy);
        Assert.False(model.HasStatus);
        Assert.Null(model.Review);

        var picker = new TaskCompletionSource<IReadOnlyList<IStorageFile>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = model.ImportFileAsync(() => picker.Task, default);
        Assert.True(model.IsBusy);
        var common = model.ImportCommonSkillFoldersCommand.ExecuteAsync(null);
        gateway.Release.SetResult([Skill("current", "Current")]);
        await common;
        var review = Assert.IsType<ImportReview>(model.Review);
        picker.SetException(new IOException("Old picker failure"));
        await delayed;
        Assert.Same(review, model.Review);
        Assert.True(model.IsListActive);
        Assert.False(model.HasStatus);
        await review.CancelAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FilePickerReleasesLateFilesAndStreamsAfterSourceChangeOrDisposal(bool opened, bool dispose)
    {
        var gateway = new CommonImportGateway();
        using var model = new SkillSettingsViewModel(gateway) { IsLocalSource = true };
        await model.InitializeAsync();
        var picked = DispatchProxy.Create<IStorageFile, PickedFile>();
        var file = (PickedFile)picked;
        var picker = new TaskCompletionSource<IReadOnlyList<IStorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var import = model.ImportFileAsync(() => picker.Task, default);
        if (opened)
        {
            picker.SetResult([picked]);
            await file.Opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        if (dispose) model.Dispose();
        else model.IsGitHubSource = true;
        using var stream = new MemoryStream("sample"u8.ToArray());
        if (opened) file.Read.SetResult(stream);
        else picker.SetResult([picked]);
        await import.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(opened, file.Opening.Task.IsCompleted);
        Assert.Equal(1, file.Disposals);
        Assert.Equal(!opened, stream.CanRead);
        Assert.Equal(0, gateway.FileReviews);
        Assert.Null(model.Review);
        Assert.False(model.IsBusy);
        Assert.False(model.HasStatus);
    }

    public class PickedFile : DispatchProxy
    {
        public TaskCompletionSource Opening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Stream> Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IStorageFile.OpenReadAsync): Opening.TrySetResult(); return Read.Task;
                case "get_Name": return "SKILL.md";
                case nameof(IDisposable.Dispose): Disposals++; return null;
                default: throw new NotSupportedException();
            }
        }
    }

    [Theory]
    [InlineData(true, 2, false)]
    [InlineData(false, 2, false)]
    [InlineData(true, 0, false)]
    [InlineData(false, 0, false)]
    [InlineData(true, 0, true)]
    [InlineData(false, 0, true)]
    public async Task CommonFolderImportStaysOnOverviewDuringWorkAndShowsSuccessEmptyOrFailure(bool compact, int count, bool fail)
    {
        var gateway = new CommonImportGateway();
        using var viewModel = new SkillSettingsViewModel(gateway) { IsCompactLayout = compact };
        await viewModel.InitializeAsync();
        var import = viewModel.ImportCommonSkillFoldersCommand.ExecuteAsync(null);
        await gateway.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(viewModel.IsListActive);
        Assert.Null(viewModel.SelectedSkill);
        Assert.True(viewModel.IsBusy);
        Assert.True(viewModel.HasStatus);
        Assert.Contains("Scanning", viewModel.StatusText, StringComparison.Ordinal);

        if (fail) gateway.Release.SetException(new IOException("Common folders unavailable."));
        else gateway.Release.SetResult(Enumerable.Range(0, count).Select(index => Skill($"imported-{index}", $"Imported {index}")).ToArray());
        await import.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Empty(viewModel.Skills);
        if (count > 0)
        {
            var review = viewModel.Review!;
            Assert.Equal(count, review.Items.Count);
            review.UnselectAllCommand.Execute(null);
            Assert.False(review.ConfirmCommand.CanExecute(null));
            review.SelectAllCommand.Execute(null);
            Assert.True(review.ConfirmCommand.CanExecute(null));
            review.Items[0].IsSelected = false;
            await review.ConfirmCommand.ExecuteAsync(null);
            Assert.Equal("imported-1", Assert.Single(viewModel.Skills).SkillId);
            Assert.Null(viewModel.Review);
        }
        Assert.True(viewModel.IsListActive);
        Assert.Null(viewModel.SelectedSkill);
        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.HasStatus);
        if (fail) Assert.True(viewModel.IsStatusError);
        else if (count == 0) Assert.True(viewModel.IsStatusWarning);
        else Assert.True(viewModel.IsStatusSuccess);
    }

    [Fact]
    public async Task CommonImportCompletionCannotReopenOverviewAfterUserChoosesSingleSkillImport()
    {
        var gateway = new CommonImportGateway();
        using var viewModel = new SkillSettingsViewModel(gateway) { IsCompactLayout = true };
        await viewModel.InitializeAsync();
        var import = viewModel.ImportCommonSkillFoldersCommand.ExecuteAsync(null);
        await gateway.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.NewSkillCommand.Execute(null);
        var status = viewModel.StatusText;
        gateway.Release.SetResult([Skill("late", "Late skill")]);
        await import.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(viewModel.IsDetailActive);
        Assert.Equal(status, viewModel.StatusText);
        Assert.Empty(viewModel.Skills);
        Assert.Null(viewModel.Review);
        Assert.Equal(1, gateway.Discards);
    }

    [Fact]
    public async Task CancellingCommonImportDiscardsTheReviewAndPreventsLateConfirmation()
    {
        var gateway = new CommonImportGateway();
        using var viewModel = new SkillSettingsViewModel(gateway) { IsCompactLayout = true };
        await viewModel.InitializeAsync();
        var import = viewModel.ImportCommonSkillFoldersCommand.ExecuteAsync(null);
        await gateway.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        gateway.Release.SetResult([Skill("one", "First")]);
        await import.WaitAsync(TimeSpan.FromSeconds(2));

        var review = viewModel.Review!;
        await review.CancelCommand.ExecuteAsync(null);
        await review.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(1, gateway.Discards);
        Assert.Empty(await gateway.ListAsync());
        Assert.Null(viewModel.Review);
        Assert.True(viewModel.IsListActive);
        Assert.False(viewModel.IsBusy);
    }

    private sealed class CommonImportGateway : ISkillManagementGateway
    {
        private IReadOnlyList<InstalledSkillRecord> _skills = [];
        public event Action? SkillsChanged { add { } remove { } }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<InstalledSkillRecord>> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Discards { get; private set; }
        public int FileReviews { get; private set; }
        public Task<ImportPreview> PreviewFileAsync(string name, Stream source, CancellationToken cancellationToken)
        {
            FileReviews++;
            throw new NotSupportedException();
        }
        public Task<IReadOnlyList<InstalledSkillRecord>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult(_skills);
        public async Task<ImportPreview> PreviewCommonAsync(CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return new(Guid.NewGuid(), (await Release.Task).Select(skill =>
                new ImportCandidate(skill.SkillId, skill.Name!, "Common folder", false)).ToArray());
        }
        public async Task<IReadOnlyList<InstalledSkillRecord>> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
        {
            var found = await Release.Task;
            return _skills = indexes.Select(i => found[i]).ToArray();
        }
        public Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default) { Discards++; return Task.CompletedTask; }
        public Task<ImportPreview> PreviewGitHubAsync(string url, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImportPreview> PreviewLocalAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string skillId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeRefresh_StaleInitializationSnapshotCannotOverwriteLatestRows(bool failRefresh)
    {
        var gateway = new BlockingSkillGateway();
        using var viewModel = new SkillSettingsViewModel(gateway);
        var firstInitialization = viewModel.InitializeAsync();
        var secondInitialization = viewModel.InitializeAsync();
        AdaptiveEditorLifecycleContract.SharedInitialization(
            Adapt(viewModel),
            firstInitialization,
            secondInitialization);
        await gateway.First.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        gateway.RaiseSkillsChanged();
        await gateway.Second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (failRefresh)
        {
            gateway.First.Response.SetResult([Skill("stale", "Stale skill")]);
            gateway.Second.Response.SetException(new InvalidDataException("Unreadable skill index."));
            await firstInitialization.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Empty(viewModel.Skills);
            Assert.Equal(SkillStatusKind.Error, viewModel.StatusKind);
            Assert.Equal("Unreadable skill index.", viewModel.StatusText);
        }
        else
        {
            gateway.Second.Response.TrySetResult([Skill("fresh", "Fresh skill")]);
            await WaitForRuntimeRefreshIdleAsync(viewModel);

            gateway.First.Response.TrySetResult([Skill("stale", "Stale skill")]);
            await viewModel.InitializeAsync();

            var skill = Assert.Single(viewModel.Skills);
            Assert.Equal("fresh", skill.SkillId);
            Assert.Equal("Fresh skill", skill.DisplayName);
            AdaptiveEditorLifecycleContract.CurrentSelectionWins(
                Adapt(viewModel),
                "fresh",
                "Stale skill");
        }
    }

    [Fact]
    public async Task DeleteThenCreate_DelayedDeleteSnapshotCannotRemoveCreatedSelection()
    {
        var gateway = new DeleteCreateRaceSkillGateway();
        using var viewModel = new SkillSettingsViewModel(gateway);
        await viewModel.InitializeAsync();
        Assert.Equal("deleted", viewModel.SelectedSkill?.SkillId);

        await viewModel.DeleteSelectedSkillCommand.ExecuteAsync(null);
        await gateway.DelayedDeleteSnapshotStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await viewModel.ImportLocalFolderAsync("/ignored");
        await viewModel.Review!.ConfirmCommand.ExecuteAsync(null);
        var created = Assert.Single(viewModel.Skills);
        Assert.Equal("created", created.SkillId);
        Assert.Same(created, viewModel.SelectedSkill);

        gateway.ReleaseDelayedDeleteSnapshot.TrySetResult();
        await WaitForRuntimeRefreshIdleAsync(viewModel);

        Assert.Same(created, Assert.Single(viewModel.Skills));
        Assert.Same(created, viewModel.SelectedSkill);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteCompletionPublishesThroughTheSameDispatcherAsRuntimeRefresh(bool compact)
    {
        var gateway = new DeleteCreateRaceSkillGateway();
        var dispatcher = new RecordingSkillDispatcher();
        using var viewModel = new SkillSettingsViewModel(gateway, uiDispatcher: dispatcher) { IsCompactLayout = compact };
        await viewModel.InitializeAsync();
        viewModel.ActivateSkill(Assert.Single(viewModel.Skills));
        var publications = new List<bool>();
        viewModel.Skills.CollectionChanged += (_, _) => publications.Add(dispatcher.IsPublishing);

        await viewModel.DeleteSelectedSkillCommand.ExecuteAsync(null);
        gateway.ReleaseDelayedDeleteSnapshot.TrySetResult();
        await viewModel.RuntimeRefreshIdle.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Empty(viewModel.Skills);
        Assert.False(viewModel.IsStatusError, viewModel.StatusText);
        Assert.NotEmpty(publications);
        Assert.All(publications, published => Assert.True(published, "Delete and refresh must share the dispatcher publication boundary."));
    }

    [Fact]
    public async Task ImportCompletionAndRetryAfterDisposalAreIgnored()
    {
        var gateway = new BlockingImportSkillGateway();
        var viewModel = new SkillSettingsViewModel(gateway);
        await viewModel.InitializeAsync();
        var publications = 0;
        viewModel.PropertyChanged += (_, _) => Interlocked.Increment(ref publications);

        var import = viewModel.ImportLocalFolderAsync("/first");
        await gateway.ImportStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await AdaptiveEditorLifecycleContract.RetiredWorkCannotPublishAsync(
            Adapt(viewModel, () => Volatile.Read(ref publications)),
            viewModel.Dispose,
            () => gateway.ReleaseImport.TrySetResult(),
            import.WaitAsync(TimeSpan.FromSeconds(2)));
        var publicationsAfterDrainage = Volatile.Read(ref publications);
        await viewModel.ImportLocalFolderAsync("/after-disposal");

        Assert.Equal(1, gateway.ImportCount);
        Assert.Equal(publicationsAfterDrainage, Volatile.Read(ref publications));
        Assert.Empty(viewModel.Skills);
        Assert.Empty(viewModel.StatusText);
    }

    private async Task WaitForRuntimeRefreshIdleAsync(SkillSettingsViewModel viewModel)
    {
        var refresh = viewModel.RuntimeRefreshIdle;
        var dispatcher = typeof(SkillSettingsViewModel)
            .GetField("_uiDispatcher", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
            .GetValue(viewModel);
        void Trace(string stage)
        {
            ThreadPool.GetAvailableThreads(out var availableWorkers, out _);
            output.WriteLine(
                $"{stage}: refresh={refresh.Status}, dispatcher={dispatcher?.GetType().Name}, application={Avalonia.Application.Current?.GetType().Name ?? "null"}, context={SynchronizationContext.Current?.GetType().Name ?? "null"}, processors={Environment.ProcessorCount}, poolThreads={ThreadPool.ThreadCount}, availableWorkers={availableWorkers}, queued={ThreadPool.PendingWorkItemCount}");
        }
        Trace("Runtime refresh wait");
        try { await refresh.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException)
        {
            Trace("Runtime refresh timeout");
            throw;
        }
    }

    private static IAdaptiveEditorLifecycleAdapter Adapt(
        SkillSettingsViewModel viewModel,
        Func<int>? publicationCount = null)
        => new DelegateAdaptiveEditorLifecycleAdapter(
            "Skills",
            () => new AdaptiveEditorSnapshot(
                IsHydrating: !viewModel.InitializeAsync().IsCompleted,
                CanMutate: !viewModel.IsDisposed && !viewModel.IsBusy && viewModel.IsRuntimeAvailable,
                viewModel.IsBusy,
                IsDirty: !string.IsNullOrWhiteSpace(viewModel.GithubUrl),
                viewModel.SelectedSkill?.SkillId,
                viewModel.SelectedSkill?.DisplayName,
                publicationCount?.Invoke() ?? 0,
                viewModel.IsRuntimeAvailable
                    ? AdaptiveEditorRuntimeState.Available
                    : AdaptiveEditorRuntimeState.Unavailable),
            viewModel);

    private static InstalledSkillRecord Skill(string id, string name)
    {
        var now = DateTimeOffset.UtcNow;
        return new InstalledSkillRecord(
            id,
            id,
            name,
            null,
            null,
            null,
            "local",
            null,
            null,
            null,
            id,
            now,
            now,
            new Dictionary<string, string>(),
            []);
    }

    private sealed class BlockingSkillGateway : ISkillManagementGateway
    {
        private int _listCount;

        public event Action? SkillsChanged;

        public PendingList First { get; } = new();

        public PendingList Second { get; } = new();

        public async Task<IReadOnlyList<InstalledSkillRecord>> ListAsync(
            CancellationToken cancellationToken = default)
        {
            var pending = Interlocked.Increment(ref _listCount) switch
            {
                1 => First,
                2 => Second,
                _ => throw new InvalidOperationException("Unexpected skill list request."),
            };
            pending.Started.TrySetResult();
            return await pending.Response.Task;
        }

        public Task<ImportPreview> PreviewGitHubAsync(
            string url,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImportPreview> PreviewCommonAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImportPreview> PreviewLocalAsync(
            string folderPath,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<InstalledSkillRecord>> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string skillId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public void RaiseSkillsChanged() => SkillsChanged?.Invoke();
    }

    private sealed class RecordingSkillDispatcher : IPresentationDispatcher
    {
        public bool IsPublishing { get; private set; }
        public bool CheckAccess() => IsPublishing;
        public Task InvokeAsync(Action action)
        {
            var previous = IsPublishing;
            IsPublishing = true;
            try { action(); }
            finally { IsPublishing = previous; }
            return Task.CompletedTask;
        }
    }

    private sealed class PendingList
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<IReadOnlyList<InstalledSkillRecord>> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DeleteCreateRaceSkillGateway : ISkillManagementGateway
    {
        private readonly object _syncRoot = new();
        private IReadOnlyList<InstalledSkillRecord> _skills = [Skill("deleted", "Deleted skill")];
        private int _listCount;

        public event Action? SkillsChanged;

        public TaskCompletionSource DelayedDeleteSnapshotStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseDelayedDeleteSnapshot { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<InstalledSkillRecord>> ListAsync(
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _listCount);
            IReadOnlyList<InstalledSkillRecord> snapshot;
            lock (_syncRoot)
            {
                snapshot = _skills.ToArray();
            }

            if (call == 2)
            {
                DelayedDeleteSnapshotStarted.TrySetResult();
                await ReleaseDelayedDeleteSnapshot.Task;
            }
            return snapshot;
        }

        public Task<ImportPreview> PreviewGitHubAsync(
            string url,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImportPreview> PreviewCommonAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImportPreview> PreviewLocalAsync(string folderPath, CancellationToken cancellationToken = default)
            => Task.FromResult(new ImportPreview(Guid.NewGuid(), [new("created", "Created skill", "Folder", false)]));
        public Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<InstalledSkillRecord>> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<InstalledSkillRecord> created = [Skill("created", "Created skill")];
            lock (_syncRoot)
            {
                _skills = created;
            }
            SkillsChanged?.Invoke();
            return Task.FromResult(created);
        }

        public Task DeleteAsync(string skillId, CancellationToken cancellationToken = default)
        {
            lock (_syncRoot)
            {
                _skills = [];
            }
            SkillsChanged?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingImportSkillGateway : ISkillManagementGateway
    {
        private int _importCount;

        public event Action? SkillsChanged
        {
            add { }
            remove { }
        }

        public int ImportCount => Volatile.Read(ref _importCount);

        public TaskCompletionSource ImportStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseImport { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<InstalledSkillRecord>> ListAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<InstalledSkillRecord>>([]);

        public Task<ImportPreview> PreviewGitHubAsync(
            string url,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImportPreview> PreviewCommonAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<InstalledSkillRecord>> ApplyImportAsync(Guid id, IReadOnlyList<int> indexes, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DiscardImportAsync(Guid id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task<ImportPreview> PreviewLocalAsync(
            string folderPath,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _importCount);
            ImportStarted.TrySetResult();
            await ReleaseImport.Task;
            return new(Guid.NewGuid(), [new("late", "Late skill", "Folder", false)]);
        }

        public Task DeleteAsync(string skillId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
