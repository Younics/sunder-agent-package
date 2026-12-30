using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Services;
using Sunder.Package.Agent.Shared.PackageViews;
using Sunder.Sdk.Avalonia.Theming;

namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentToolInvocationRowViewModel : AgentTranscriptRowViewModel,
    ITranscriptToolRow,
    ITranscriptToolDetailRefreshSource,
    IDisposable
{
    private readonly Func<AgentTurnRecord, AgentTurnItemRecord, IReadOnlyList<AgentChildSessionLinkViewModel>>? _childSessionLinksResolver;
    private readonly TranscriptToolDetailState _detailState;
    TranscriptToolDetailState ITranscriptToolRow.DetailState => _detailState;

    bool ITranscriptToolRow.TryMaterializeDetails(TranscriptToolExpansionRequest request, TranscriptToolDetailData? data,
        out TranscriptToolDetailViewModel? details) => TryMaterializeDetails(request, data, out details);
    private AgentTurnRecord _turn;
    private AgentTurnItemRecord _currentItem;
    private TranscriptToolProjection _projection;
    private Guid? _resultTurnId;
    private IReadOnlyList<AgentChildSessionLinkViewModel>? _recordedChildLinks;
    private bool _disposed;

    internal AgentToolInvocationRowViewModel(
        AgentTurnRecord turn,
        AgentTurnItemRecord item,
        TranscriptToolProjection projection,
        AgentToolPresentationService presentationService,
        Func<AgentTranscriptToolDetailRequest, CancellationToken, Task<AgentTranscriptToolDetailRecord?>> loadDetail,
        Func<AgentTurnRecord, AgentTurnItemRecord, IReadOnlyList<AgentChildSessionLinkViewModel>>? childSessionLinksResolver = null)
        : base(turn.TurnId, turn.CreatedAtUtc, projection.AnchorKey)
    {
        _turn = turn;
        _currentItem = item;
        _projection = projection;
        _childSessionLinksResolver = childSessionLinksResolver;
        _resultTurnId = item.Kind == AgentTurnItemKind.ToolResult ? turn.TurnId : null;
        _detailState = new TranscriptToolDetailState(
            projection,
            loadDetail,
            presentationService.ResolveAsync);
        _detailState.Changed += OnDetailStateChanged;
        _detailState.Invalidated += OnDetailVisualInvalidated;
        _detailState.RefreshRequested += OnDetailRefreshRequested;
        ApplyHeaderProjection();
        RefreshChildSessionLinks();
        TranscriptToolDiagnostics.HeaderViewModelCreated();
    }

    public string ToolLabel => _projection.ToolLabel;
    internal TranscriptActivityMember ActivityMember => TranscriptActivityGrouping.Describe(_projection);
    public string StatusText => _projection.StatusText;
    public string StatusIconText => _projection.StatusIconText;
    public string HeaderDetailText => string.Equals(_projection.ToolId, "write", StringComparison.OrdinalIgnoreCase)
        ? string.Join(" · ", new[] { _projection.HeaderHint, _projection.ErrorSummary }.Where(value => !string.IsNullOrWhiteSpace(value)))
        : FirstNonBlank(_projection.ErrorSummary, _projection.HeaderHint) ?? string.Empty;
    public string SummaryText => string.IsNullOrWhiteSpace(HeaderDetailText)
        ? ToolLabel
        : $"{ToolLabel} {HeaderDetailText}";
    public bool HasHeaderDetail => !string.IsNullOrWhiteSpace(HeaderDetailText);
    public bool HasDetails => _projection.HasDetails;
    public long DetailRevision => _projection.DetailRevision;
    public Guid SessionId => _projection.SessionId;
    internal TranscriptToolExpansionState ExpansionState => _detailState.State;
    public bool IsExpanded
    {
        get => _detailState.IsExpanded;
        set
        {
            if (!value)
            {
                CollapseDetails();
            }
        }
    }
    public bool IsPreparing => _detailState.IsPreparing;
    public bool IsDetailLoadFailed => !string.IsNullOrEmpty(_detailState.FailureText);
    internal TranscriptToolDetailViewModel? ExpandedDetails => IsExpanded ? _detailState.Details : null;
    public bool HasMaterializedDetails => _detailState.Details is not null;
    public string DetailLoadFailureText => _detailState.FailureText;
    public string ExpandGlyph => IsExpanded ? "▴" : IsPreparing ? "◷" : "▾";
    public string ExpansionAnnouncement => ExpansionState switch
    {
        TranscriptToolExpansionState.Preparing => $"Preparing {ToolLabel} details.",
        TranscriptToolExpansionState.Expanded => $"{ToolLabel} details expanded.",
        TranscriptToolExpansionState.Refreshing => $"Updating {ToolLabel} details. Previous details remain visible.",
        TranscriptToolExpansionState.DetailLoadFailed => $"{ToolLabel} details failed to load. {DetailLoadFailureText}",
        _ => $"{ToolLabel} details collapsed.",
    };
    public string HeaderAccessibilityText => string.Join(
        ". ",
        new[] { ToolLabel, StatusText, HeaderDetailText, ExpansionAnnouncement }
            .Where(value => !string.IsNullOrWhiteSpace(value)));

    public IBrush? StateBrush { get; private set; }
    public IBrush? StateSoftBrush { get; private set; }
    public Guid? ResultTurnId => _resultTurnId;
    public bool IsFailed => _projection.State == TranscriptToolState.Failed;
    public bool IsRunning => _projection.IsRunning;
    public bool IsCompleted => _projection.State == TranscriptToolState.Completed;
    public ObservableCollection<AgentChildSessionLinkViewModel> ChildSessionLinks { get; } = [];
    public AgentChildSessionLinkViewModel? ChildSessionLink => ChildSessionLinks.FirstOrDefault();
    public bool HasChildSessionLinks => ChildSessionLinks.Count > 0;
    public bool HasChildSessionLink => HasChildSessionLinks;
    public bool CanContinueFromRecordedWork => IsExpanded && _recordedChildLinks is { Count: > 0 }
        && (_currentItem.ToolExecutionStatus is AgentToolExecutionStatus.Ambiguous or AgentToolExecutionStatus.Failed
            || ChildSessionLinks.Any(child => child.ParentInterrupted));
    public string ChildSessionDisplayText => ChildSessionLink is null
        ? string.Empty
        : string.IsNullOrWhiteSpace(HeaderDetailText)
            ? ChildSessionLink.DisplayText
            : HeaderDetailText;

    internal TranscriptToolExpansionRequest? BeginExpansion() => _detailState.BeginExpansion();

    internal Task<TranscriptToolDetailData?> LoadDetailsAsync(
        TranscriptToolExpansionRequest request,
        CancellationToken cancellationToken)
        => _detailState.LoadAsync(request, cancellationToken);

    internal bool IsCurrentExpansion(TranscriptToolExpansionRequest request)
        => _detailState.IsCurrent(request);

    internal bool TryMaterializeDetails(
        TranscriptToolExpansionRequest request,
        TranscriptToolDetailData? detail,
        out TranscriptToolDetailViewModel? details)
    {
        if (!_detailState.TryMaterialize(request, detail, out details)) return false;
        if (detail?.Detail is { ToolOwnerPackageId: AgentDelegationProtocol.SubagentsPackage,
                ToolId: "task" or "delegate_tasks", StructuredPayloadJson: { } payload })
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("recordedChildRuns", out var value)
                    && value.Deserialize<AgentRecordedChildLink[]>() is { } links)
                    _recordedChildLinks = links.Select(AgentChildSessionLinkViewModel.FromRecordedRun).ToArray();
            }
            catch (JsonException)
            {
                // A legacy or transport-truncated payload can still display ordinary tool details.
                _recordedChildLinks = null;
            }
            RefreshChildSessionLinks();
        }
        return true;
    }

    internal bool CommitExpansion(TranscriptToolExpansionRequest request)
        => _detailState.CommitExpanded(request);

    internal void FailExpansion(TranscriptToolExpansionRequest request, Exception exception)
        => _detailState.Fail(request, exception);

    internal void CollapseDetails() => _detailState.Collapse();

    event Action? ITranscriptToolExpansionOwner.DetailVisualInvalidated
    {
        add => DetailVisualInvalidated += value;
        remove => DetailVisualInvalidated -= value;
    }

    private event Action? DetailVisualInvalidated;
    public event Action? DetailRefreshRequested;
    private void OnDetailRefreshRequested() => DetailRefreshRequested?.Invoke();

    void ITranscriptToolExpansionOwner.OnDetailVisualInvalidated() => CollapseDetails();

    private void OnDetailVisualInvalidated() => DetailVisualInvalidated?.Invoke();

    internal void ApplyResult(
        AgentTurnRecord turn,
        AgentTurnItemRecord item,
        TranscriptToolProjection projection)
    {
        _resultTurnId = turn.TurnId;
        _currentItem = item;
        UpdateProjection(projection);
        OnPropertyChanged(nameof(ResultTurnId));
        RefreshChildSessionLinks();
    }

    internal void UpdateProjection(
        AgentTurnRecord turn,
        AgentTurnItemRecord item,
        TranscriptToolProjection projection)
    {
        _turn = turn;
        _currentItem = item;
        UpdateProjection(projection);
        RefreshChildSessionLinks();
    }

    private void UpdateProjection(TranscriptToolProjection projection)
    {
        if (projection.SameInvocation(_projection) && projection.DetailRevision < _projection.DetailRevision) return;
        if (!projection.SameInvocation(_projection) || projection.DetailRevision != _projection.DetailRevision)
            _recordedChildLinks = null;
        _projection = projection;
        _detailState.UpdateProjection(projection);
        ApplyHeaderProjection();
    }

    private void ApplyHeaderProjection()
    {
        StateBrush = AgentThemeBrushes.Resolve(TranscriptToolStates.Brush(_projection.State));
        StateSoftBrush = AgentThemeBrushes.Resolve(TranscriptToolStates.SoftBrush(_projection.State));
        OnPropertyChanged(nameof(ToolLabel));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusIconText));
        OnPropertyChanged(nameof(HeaderDetailText));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(HasHeaderDetail));
        OnPropertyChanged(nameof(HasDetails));
        OnPropertyChanged(nameof(DetailRevision));
        OnPropertyChanged(nameof(SessionId));
        OnPropertyChanged(nameof(StateBrush));
        OnPropertyChanged(nameof(StateSoftBrush));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(HeaderAccessibilityText));
    }

    private void OnDetailStateChanged()
    {
        if (_detailState.State == TranscriptToolExpansionState.Collapsed && _recordedChildLinks is not null)
        {
            _recordedChildLinks = null;
            RefreshChildSessionLinks();
        }
        OnPropertyChanged(nameof(CanContinueFromRecordedWork));
        OnPropertyChanged(nameof(ExpansionState));
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(IsPreparing));
        OnPropertyChanged(nameof(IsDetailLoadFailed));
        OnPropertyChanged(nameof(ExpandedDetails));
        OnPropertyChanged(nameof(HasMaterializedDetails));
        OnPropertyChanged(nameof(DetailLoadFailureText));
        OnPropertyChanged(nameof(ExpandGlyph));
        OnPropertyChanged(nameof(ExpansionAnnouncement));
        OnPropertyChanged(nameof(HeaderAccessibilityText));
    }

    public void RefreshChildSessionLink() => RefreshChildSessionLinks();

    public void RefreshChildSessionLinks()
    {
        var links = _recordedChildLinks ?? _childSessionLinksResolver?.Invoke(_turn, _currentItem) ?? [];
        var desiredSessionIds = links.Select(link => link.SessionId).ToHashSet();
        for (var index = ChildSessionLinks.Count - 1; index >= 0; index--)
        {
            if (!desiredSessionIds.Contains(ChildSessionLinks[index].SessionId))
            {
                ChildSessionLinks.RemoveAt(index);
            }
        }
        for (var index = 0; index < links.Count; index++)
        {
            var link = links[index];
            var existingIndex = FindChildSessionLinkIndex(link.SessionId);
            if (existingIndex < 0)
            {
                ChildSessionLinks.Insert(index, link);
                continue;
            }
            var existing = ChildSessionLinks[existingIndex];
            if (existing.RunRevision != link.RunRevision)
                ChildSessionLinks[existingIndex] = link;
            else
                existing.Update(link.Title, link.Subtitle, ParseLinkStatus(link.StatusText), link.Progress, link.ParentInterrupted);
            if (existingIndex != index)
            {
                ChildSessionLinks.Move(existingIndex, index);
            }
        }
        OnPropertyChanged(nameof(ChildSessionLink));
        OnPropertyChanged(nameof(HasChildSessionLinks));
        OnPropertyChanged(nameof(HasChildSessionLink));
        OnPropertyChanged(nameof(CanContinueFromRecordedWork));
        OnPropertyChanged(nameof(ChildSessionDisplayText));
    }

    private int FindChildSessionLinkIndex(Guid sessionId)
    {
        for (var index = 0; index < ChildSessionLinks.Count; index++)
        {
            if (ChildSessionLinks[index].SessionId == sessionId)
            {
                return index;
            }
        }
        return -1;
    }

    private static AgentRunStatus ParseLinkStatus(string statusText)
        => string.Equals(statusText, "Done", StringComparison.OrdinalIgnoreCase)
            ? AgentRunStatus.Completed
            : Enum.TryParse<AgentRunStatus>(statusText, ignoreCase: true, out var status)
                ? status
                : AgentRunStatus.Idle;

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _detailState.Changed -= OnDetailStateChanged;
        _detailState.Invalidated -= OnDetailVisualInvalidated;
        _detailState.RefreshRequested -= OnDetailRefreshRequested;
        _detailState.Dispose();
        DetailVisualInvalidated = null;
        DetailRefreshRequested = null;
        ChildSessionLinks.Clear();
        TranscriptToolDiagnostics.HeaderViewModelDestroyed();
    }
}
