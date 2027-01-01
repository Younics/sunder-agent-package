namespace Sunder.Package.Agent.PackageViews;

public sealed partial class AgentChatViewModel
{
    private const int MaximumDraftLength = 16_384;

    // Both callbacks run on the presentation dispatcher. Only an ordinary,
    // unsent text edit may outlive this document. A command in progress (even
    // one awaiting reconciliation) still owns its original draft.
    private string? DraftScope()
    {
        if (_disposed || !_isInitialized || _hasStartupError || _isApplyingChatSnapshot
            || _isReconcilingSessionSelection || _isRestoringReconciledSessionSelection
            || !IsSelectedSessionRunInactive || IsRollbackPending || HasPendingAttachments
            || IsAttachmentPreviewVisible || IsComposerDropTargetActive
            || _appliedRuntimeInstanceId is not { Length: > 0 and <= 256 } runtime
            || SelectedWorkspace?.WorkspaceId is not { Length: > 0 and <= 256 } workspace
            || SelectedProfile?.ProfileId is not { Length: > 0 and <= 256 } profile
            || SelectedSession is not { IsRenameActive: false } session || session.SessionId == Guid.Empty
            || DisplayedSession?.SessionId != session.SessionId || session.Session.WorkspaceId != workspace)
            return null;

        // Compare a complete, unambiguous prefix. The remaining text is opaque:
        // no deserialization, selection changes, navigation or command replay.
        return FormattableString.Invariant(
            $"chat.v1:{runtime.Length}:{runtime}{workspace.Length}:{workspace}{profile.Length}:{profile}{session.SessionId:N}:");
    }

    internal string CaptureUnsentDraft()
    {
        if (DraftMessage is not { Length: > 0 and <= MaximumDraftLength } text
            || DraftScope() is not { } scope || scope.Length + text.Length > MaximumDraftLength
            || SelectedSession!.DraftMessage != text || !_draftRevisions.ContainsKey(SelectedSession.SessionId))
            return string.Empty;
        return scope + text;
    }

    internal void RestoreUnsentDraft(string value)
    {
        if (value is not { Length: > 0 and <= MaximumDraftLength } || !string.IsNullOrEmpty(DraftMessage)
            || DraftScope() is not { } scope || value.Length <= scope.Length
            || !value.StartsWith(scope, StringComparison.Ordinal)
            || !string.IsNullOrEmpty(SelectedSession!.DraftMessage)
            || _draftRevisions.ContainsKey(SelectedSession.SessionId)) return;

        // Take the normal edit path, including the per-session revision. Even
        // a subsequent edit back to an empty composer supersedes this transfer.
        DraftMessage = value[scope.Length..];
    }
}
