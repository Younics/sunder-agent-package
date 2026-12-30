using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.Package.Agent.Runtime;

namespace Sunder.Package.Agent.PackageViews;

public sealed class AgentMessageMode
{
    internal static readonly AgentMessageMode Steer = new(AgentRunCommandKind.Steer, "Deliver at the next model request");
    internal static readonly AgentMessageMode Queue = new(AgentRunCommandKind.Queue, "Start a new turn after this run finishes");
    internal static readonly AgentMessageMode Replace = new(AgentRunCommandKind.Replace, "Stop this run and start with this message");

    private AgentMessageMode(AgentRunCommandKind kind, string description)
    {
        Kind = kind;
        Description = description;
    }

    internal AgentRunCommandKind Kind { get; }
    public string Name => Kind.ToString();
    public string Description { get; }
}

public sealed partial class AgentChatViewModel
{
    private (Guid? Session, long? Revision) _modeTarget;
    private AgentPendingMessageRowViewModel[] _pendingMessages = [];

    public IReadOnlyList<AgentMessageMode> MessageModes { get; } =
        [AgentMessageMode.Steer, AgentMessageMode.Queue, AgentMessageMode.Replace];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SendToolTip))]
    [NotifyCanExecuteChangedFor(nameof(SendMessageCommand))]
    private AgentMessageMode _selectedMessageMode = AgentMessageMode.Steer;

    private bool HasSessionWork => (IsSelectedSessionRunActive || HasPendingSessionInputs) && !IsRollbackPending;
    private bool HasDraftText => !string.IsNullOrWhiteSpace(DraftMessage);
    private bool AcceptsBusyInput => HasSessionWork && _runCoordinator is IAgentBusyInputGateway;
    public bool ShowMessageMode => AcceptsBusyInput && IsSelectedSessionRunActive && HasDraftText;
    public bool ShowStopAction => HasSessionWork && (!AcceptsBusyInput || !HasDraftText);
    public bool ShowSendAction => AcceptsBusyInput
        ? HasDraftText
        : !IsSelectedSessionSendPending() && (IsSelectedSessionRunInactive || IsRollbackPending);
    public string SendToolTip => AcceptsBusyInput ? SelectedMessageMode.Description : "Send";

    private bool CanSendMessage()
    {
        if (!CanUseChat || IsSelectedSessionSendPending()) return false;
        if (!HasSessionWork) return HasDraftText || HasPendingAttachments;
        return AcceptsBusyInput && HasDraftText && !HasPendingAttachments && SelectedSession?.DisplayedRunRevision is not null
            && (IsSelectedSessionRunActive || SelectedMessageMode == AgentMessageMode.Queue);
    }

    private void RefreshComposerActions()
    {
        // Never carry a replacement over to a different run. Between queued
        // turns there is no active request to steer or replace.
        var target = (SelectedSession?.SessionId, SelectedSession?.DisplayedRunRevision);
        if (!IsSelectedSessionRunActive && HasPendingSessionInputs)
            SelectedMessageMode = AgentMessageMode.Queue;
        else if (_modeTarget != target || !AcceptsBusyInput)
            SelectedMessageMode = AgentMessageMode.Steer;
        _modeTarget = target;

        NotifyComposerButtons();
        OnPropertyChanged(nameof(SendToolTip));
    }

    private void NotifyComposerButtons()
    {
        OnPropertyChanged(nameof(ShowMessageMode));
        OnPropertyChanged(nameof(ShowStopAction));
        OnPropertyChanged(nameof(ShowSendAction));
        SendMessageCommand.NotifyCanExecuteChanged();
    }

    private void RefreshPendingMessages()
    {
        var pending = DisplayedSession is { } session && session.SessionId == SelectedSession?.SessionId
            ? SelectedInputStatus?.PendingMessages : null;
        if (_pendingMessages.Select(row => row.Message).SequenceEqual(pending ?? [])) return;
        OnTimelineRowsChanging(isPageApplication: false);
        _pendingMessages = pending?.Select(message =>
            _pendingMessages.FirstOrDefault(row => row.Message == message) ?? new AgentPendingMessageRowViewModel(message)).ToArray() ?? [];
        _transcriptItemsProjection.RefreshSuffix();
        OnTimelineRowsChanged();
    }

    private IReadOnlyList<AgentTranscriptRowViewModel> ProjectTranscriptTail(IReadOnlyList<AgentTranscriptRowViewModel> rows)
    {
        if (_pendingMessages.Length == 0 || _timeline.HasNewerRows || _timeline.SessionId != DisplayedSession?.SessionId)
            return [RunActivityRow, TailSentinelRow];
        // A persisted turn can arrive before the receipt's session notification.
        // Put new tool activity and responses above messages still in the inbox.
        var delivered = rows.OfType<AgentTextTranscriptRowViewModel>().Select(row => row.RowId).ToHashSet();
        return [RunActivityRow, .. _pendingMessages.Where(row => !delivered.Contains(row.RowId)), TailSentinelRow];
    }
}
