using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Generated.Packages.Younics_Sunder_Package_Maker_Services;
using Sunder.Package.Agent.Shared.PackageViews;
using Sunder.Package.Agent.Shared.Presentation;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Builder;

internal sealed record PairedProjectRow(BuilderPairedProject Project)
{
    public string Technology => Project.Kind switch
    {
        BuilderProjectKind.Dotnet => ".NET", BuilderProjectKind.Node => "Node.js", _ => "Locate on Host",
    };
    public string Summary => Project.Request?.State == "pending" ? $"{Technology} · Awaiting review"
        : Project.Activity is { } job ? $"{Technology} · {job.State}" : Technology;
}

[SunderPackageView("younics.sunder.package.maker.projects", "Sunder Package Maker",
    IconPath = "Assets/builder-icon.png", DefaultPlacement = PackageViewPlacement.Middle)]
public sealed partial class BuilderView : UserControl, IDisposable
{
    private readonly IBuilderRuntimeService? _runtime;
    private readonly AdaptiveMasterDetail _layout;
    private PresentationTaskScope? _visible;
    private BuilderPairedProjects? _catalog;
    private string? _selected, _sending;
    private bool _compact, _detail, _applying, _stale = true;
    private long _revision;
    private TaskCompletionSource _refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BuilderView()
    {
        InitializeComponent();
        _layout = new(this, Layout, Master, Detail, compact => { _compact = compact; UpdateLayoutMode(); });
    }

    [ActivatorUtilitiesConstructor]
    internal BuilderView(IBuilderRuntimeService runtime) : this() => _runtime = runtime;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_runtime is null || _visible is not null) return;
        _visible = new(PresentationTaskScope.PropagateExpectedFailure, PresentationDispatcher.Capture().ShutdownToken);
        _visible.Run(ObserveAsync);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void Stop()
    {
        _revision++;
        _visible?.Dispose();
        _visible = null;
        _stale = true;
        _sending = null;
        UpdateLayoutMode();
    }

    public void Dispose()
    {
        Stop();
        _layout.Dispose();
    }

    private async Task ObserveAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var wake = _refresh;
            var revision = _revision;
            if (IsEffectivelyVisible && _sending is null)
            {
                try
                {
                    var data = await BuilderContent.ReadAsync<BuilderPairedProjects>(_runtime!.PairedProjectsAsync(token), token);
                    if (!token.IsCancellationRequested && revision == _revision) Apply(data);
                }
                catch (Exception error) when (PresentationExceptionPolicy.IsExpectedOperationFailure(error))
                {
                    if (token.IsCancellationRequested) return;
                    if (revision == _revision)
                    {
                        _stale = true;
                        Notice.Text = "Projects unavailable. Reconnecting to the Host…";
                        Notice.IsVisible = true;
                        Empty.IsVisible = false;
                        UpdateLayoutMode();
                    }
                }
            }
            var active = _catalog?.Projects.Any(p => p.Activity?.State == "running" || p.Request?.State == "pending") == true;
            await ViewPolling.WaitAsync(wake, TimeSpan.FromSeconds(active ? 2 : 8), token);
            if (wake == _refresh && wake.Task.IsCompleted) _refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void Apply(BuilderPairedProjects data)
    {
        _stale = false;
        Notice.IsVisible = false;
        var replaced = _catalog?.BackendId != data.BackendId;
        if (replaced) _selected = null;
        if (replaced || _catalog is null || !_catalog.Projects.SequenceEqual(data.Projects))
        {
            _applying = true;
            try
            {
                var rows = data.Projects.Select(p => new PairedProjectRow(p)).ToArray();
                Projects.ItemsSource = rows;
                Projects.SelectedItem = rows.SingleOrDefault(row => row.Project.Key == _selected);
                if (Projects.SelectedItem is null) { _selected = null; _detail = false; }
            }
            finally { _applying = false; }
        }
        _catalog = data;
        Empty.Text = "No saved projects. Create a project or open a folder in Package Maker on the Host.";
        Empty.IsVisible = data.Projects.Length == 0;
        UpdateLayoutMode();
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => _refresh.TrySetResult();
    private void OnBack(object? sender, RoutedEventArgs e) { _detail = false; UpdateLayoutMode(); }
    private void OnProjectTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: PairedProjectRow row }) Select(row);
    }
    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_applying && Projects.SelectedItem is PairedProjectRow row) Select(row);
    }
    private void Select(PairedProjectRow row)
    {
        if (_selected != row.Project.Key) DetailScroll.Offset = default;
        _selected = row.Project.Key;
        _detail = true;
        UpdateLayoutMode();
    }

    private void UpdateLayoutMode()
    {
        Master.IsVisible = !_compact || !_detail;
        Detail.IsVisible = !_compact || _detail;
        Back.IsVisible = _compact;
        var project = _catalog?.Projects.SingleOrDefault(p => p.Key == _selected);
        Prompt.IsVisible = project is null;
        DetailScroll.IsVisible = project is not null;
        if (project is null) return;
        ProjectName.Text = project.Name;
        Identity.Text = $"{new PairedProjectRow(project).Technology} · {project.PackageId}";
        Sdk.IsVisible = project.LastSdk is not null;
        Sdk.Text = $"Last used SDK: {project.LastSdk}";
        Progress.IsVisible = project.Activity?.State == "running";
        Activity.Text = project.Activity is { } job
            ? $"{job.Operation} · {(job.State == "running" ? job.Phase.ToString() : job.State)}"
            : "No recent jobs";
        LastBuild.IsVisible = project.Activity?.LastSuccessfulBuildAtUtc is not null;
        LastBuild.Text = $"Built {project.Activity?.LastSuccessfulBuildAtUtc?.ToLocalTime():g}";
        Build.IsEnabled = Archive.IsEnabled = !_stale && _sending is null && project.CanRequest;
        Review.Text = _sending == project.Key ? "Sending request…" : project.Request is { } request
            ? $"{(request.Operation == "archive" ? "Bundle" : "Build")} · " + (request.State switch
            {
                "pending" => $"Awaiting review until {request.ExpiresAtUtc.ToLocalTime():t}",
                "approved" => "Approved on Host",
                _ => "Declined on Host",
            })
            : Progress.IsVisible ? "A job is running on the Host."
            : project.CanRequest ? "Requests expire after 10 minutes." : "Check setup and pending requests on the Host.";
    }

    private void OnBuild(object? sender, RoutedEventArgs e) => Request("build");
    private void OnArchive(object? sender, RoutedEventArgs e) => Request("archive");
    private void Request(string operation)
    {
        if (_sending is not null || _stale || _catalog is not { } catalog || _visible is null
            || catalog.Projects.SingleOrDefault(p => p.Key == _selected) is not { CanRequest: true } project) return;
        _sending = project.Key;
        _stale = true;
        _revision++;
        UpdateLayoutMode();
        _visible.Run(async token =>
        {
            try { await _runtime!.RequestBuildAsync(catalog.BackendId, project.Key, operation, token); }
            catch (Exception error) when (PresentationExceptionPolicy.IsExpectedOperationFailure(error))
            {
                if (token.IsCancellationRequested) return;
                Notice.Text = "Request unconfirmed. Checking the Host…";
                Notice.IsVisible = true;
            }
            if (token.IsCancellationRequested) return;
            _sending = null;
            _refresh.TrySetResult(); // Read back the result. Never resubmit a request automatically.
        });
    }
}
