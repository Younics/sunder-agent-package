using System.Text.Json;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Shared.Storage;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;

namespace Sunder.Package.Agent.Services;

public sealed class AgentChatSelectionStateService
{
    private readonly Func<AgentChatPreferencesRequest, CancellationToken, ValueTask<AgentChatPreferences>> _read;
    private readonly Func<AgentChatPreferencesUpdate, CancellationToken, ValueTask<AgentChatPreferences>> _update;
    private readonly SemaphoreSlim _enterPreferenceGate = new(1, 1);
    private readonly AgentChatPreferencesStore? _local;
    private AgentChatPreferences? _current;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal AgentChatSelectionStateService(AgentServices.IAgentRuntimeService owner)
    {
        _read = owner.GetChatPreferencesAsync;
        _update = owner.UpdateChatPreferencesAsync;
        UsesOwner = true;
    }

    // In-process views use the same typed operations and storage layout. A
    // generated App always resolves the owner, including on an offline Host.
    public AgentChatSelectionStateService(IPackageContext packageContext)
    {
        _local = new AgentChatPreferencesStore(packageContext.Storage.State, Guid.NewGuid().ToString("N"));
        _read = _local.ReadAsync;
        _update = _local.UpdateAsync;
    }

    internal bool UsesOwner { get; }
    internal AgentChatSelection? CurrentSelection => Volatile.Read(ref _current)?.Selection;
    internal event Action? SelectionChanged;
    internal event Action<string?>? SelectedWorkspaceChanged;
    internal event Action? SendOnEnterChanged;
    internal bool SendOnEnter => Volatile.Read(ref _current)?.SendOnEnter ?? true;

    internal void Observe(AgentChatPreferences preferences)
        => Observe(preferences, null, authoritative: true);

    private void Observe(AgentChatPreferences preferences, AgentChatPreferences? startedWith, bool authoritative = false)
    {
        AgentChatPreferences? previous;
        do
        {
            previous = Volatile.Read(ref _current);
            if (previous?.RuntimeInstanceId == preferences.RuntimeInstanceId && previous.Revision >= preferences.Revision)
                return;
            // The gateway fences snapshots and replay by observation generation.
            // A delayed read or command reply cannot switch the instance back.
            if (!authoritative && previous?.RuntimeInstanceId != preferences.RuntimeInstanceId
                && !ReferenceEquals(startedWith, previous)) return;
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref _current, preferences, previous), previous));

        if ((previous?.SendOnEnter ?? true) != preferences.SendOnEnter) Notify(SendOnEnterChanged);
        if (previous?.Selection != preferences.Selection) Notify(SelectionChanged);
        if (previous?.Selection.WorkspaceId == preferences.Selection.WorkspaceId || SelectedWorkspaceChanged is not { } changed)
            return;
        foreach (Action<string?> handler in changed.GetInvocationList())
        {
            try { handler(preferences.Selection.WorkspaceId); }
            catch { /* A cached view cannot block the other listeners. */ }
        }
    }

    private static void Notify(Action? listeners)
    {
        if (listeners is null) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); }
            catch { /* A cached view cannot block the other listeners. */ }
        }
    }

    internal async Task LoadPreferencesAsync(CancellationToken token, IAgentPresentationInitialization? observation = null)
    {
        await _enterPreferenceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            // A queued read can outlive the subscription while a save is in flight.
            var before = Volatile.Read(ref _current);
            if (observation?.ObservedRuntimeFor(this) is { } runtime && before?.RuntimeInstanceId == runtime) return;
            Observe(await _read(new(), token).ConfigureAwait(false), before);
        }
        finally { _enterPreferenceGate.Release(); }
    }

    internal async Task SaveSendOnEnterAsync(bool enabled, CancellationToken token)
    {
        await _enterPreferenceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var before = Volatile.Read(ref _current);
            var current = await _read(new(), token).ConfigureAwait(false);
            var result = current.SendOnEnter == enabled ? current : await _update(
                new(current.RuntimeInstanceId, current.Revision, SendOnEnter: enabled), token).ConfigureAwait(false);
            Observe(result, before);
            if (result.RuntimeInstanceId != current.RuntimeInstanceId || SendOnEnter != enabled)
                throw new InvalidOperationException("Chat preferences changed. Reload settings and try again.");
        }
        finally { _enterPreferenceGate.Release(); }
    }

    public async Task<string?> GetSelectedWorkspaceIdAsync(CancellationToken cancellationToken = default)
        => (await _read(new(), cancellationToken).ConfigureAwait(false)).Selection.WorkspaceId;

    public async Task<Guid?> GetSelectedSessionIdAsync(string? workspaceId, CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(workspaceId) ? null
            : (await _read(new(workspaceId.Trim()), cancellationToken).ConfigureAwait(false)).Selection.SessionId;

    public async Task<string?> GetSelectedProfileIdAsync(CancellationToken cancellationToken = default)
        => (await _read(new(), cancellationToken).ConfigureAwait(false)).Selection.ProfileId;

    internal async Task SaveSelectionAsync(AgentChatSelection selection, AgentChatPreferences? expected, CancellationToken token)
    {
        var before = Volatile.Read(ref _current);
        expected ??= await _read(new(), token).ConfigureAwait(false);
        if (before is not null && before.RuntimeInstanceId != expected.RuntimeInstanceId) return;
        var result = expected.Selection == selection ? expected : await _update(
            new(expected.RuntimeInstanceId, expected.Revision, selection), token).ConfigureAwait(false);
        // The change stream reconciles a competing write. Never retry a
        // selection against a newer revision on behalf of an older view.
        Observe(result, before);
    }

    internal async Task ClearDeletedSessionAsync(string? workspaceId, Guid sessionId, string? instanceId, CancellationToken token)
    {
        var current = await _read(new(), token).ConfigureAwait(false);
        if (UsesOwner && current.RuntimeInstanceId != instanceId
            || current.Selection.WorkspaceId != workspaceId || current.Selection.SessionId != sessionId) return;
        await SaveSelectionAsync(current.Selection with { SessionId = null }, current, token).ConfigureAwait(false);
    }

    public async Task SaveSelectedWorkspaceIdAsync(string? workspaceId, CancellationToken cancellationToken = default)
    {
        var current = await _read(new(), cancellationToken).ConfigureAwait(false);
        workspaceId = Normalize(workspaceId);
        var session = await GetSelectedSessionIdAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        var profile = WorkspaceProfileId.Allows(current.Selection.ProfileId, workspaceId) ? current.Selection.ProfileId : null;
        await SaveSelectionAsync(new(profile, workspaceId, session), current, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveSelectedSessionIdAsync(string? workspaceId, Guid? sessionId, CancellationToken cancellationToken = default)
    {
        var current = await _read(new(), cancellationToken).ConfigureAwait(false);
        if (Normalize(workspaceId) is not { } id) return;
        if (id != current.Selection.WorkspaceId)
        {
            if (_local is not null) await _local.RememberAsync(id, sessionId, cancellationToken).ConfigureAwait(false);
            return;
        }
        await SaveSelectionAsync(current.Selection with { SessionId = sessionId }, current, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveSelectedProfileIdAsync(string? profileId, CancellationToken cancellationToken = default)
    {
        var current = await _read(new(), cancellationToken).ConfigureAwait(false);
        await SaveSelectionAsync(current.Selection with { ProfileId = Normalize(profileId) }, current, cancellationToken).ConfigureAwait(false);
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

[SunderPackageCodeRole(SunderPackageCodeRole.Shared)]
internal sealed class AgentChatPreferencesStore(
    IPackageKeyValueStore state, string instanceId,
    Action<AgentChatPreferences?>? changed = null, Func<AgentChatSelection, bool>? valid = null,
    Action? workspaceChanged = null)
{
    private const string Key = "agent.chat.preferences.v1";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AgentChatPreferences? _current;

    internal async ValueTask<AgentChatPreferences> ReadAsync(AgentChatPreferencesRequest request, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(token).ConfigureAwait(false);
            var id = request.WorkspaceId;
            if (string.IsNullOrWhiteSpace(id) || id == current.Selection.WorkspaceId) return current;
            var session = await RememberedSessionAsync(id, token).ConfigureAwait(false);
            var profile = WorkspaceProfileId.Allows(current.Selection.ProfileId, id) ? current.Selection.ProfileId : null;
            return current with { Selection = new(profile, id, session) };
        }
        finally { _gate.Release(); }
    }

    internal async ValueTask<AgentChatPreferences> UpdateAsync(AgentChatPreferencesUpdate update, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(token).ConfigureAwait(false);
            // Cancellation can race the gate handoff or a storage read. An
            // abandoned update must not report a conflict or a successful no-op.
            token.ThrowIfCancellationRequested();
            if (update.ExpectedRuntimeInstanceId != instanceId || update.ExpectedRevision != current.Revision) return current;
            if ((update.Selection is null) == (update.SendOnEnter is null))
                throw new AgentOwnerOperationException("Choose one chat preference to update.");
            var next = current with
            {
                Selection = update.Selection ?? current.Selection,
                SendOnEnter = update.SendOnEnter ?? current.SendOnEnter,
            };
            if (current == next) return current;
            if (update.Selection is { } selection && valid?.Invoke(selection) == false)
                throw new AgentOwnerOperationException("The selected chat is unavailable.");

            // The active tuple is always a single write. Checkpoint the old
            // workspace first: if interrupted it remains the active tuple.
            if (current.Selection.WorkspaceId is { } previous && previous != next.Selection.WorkspaceId)
            {
                await RememberAsync(previous, current.Selection.SessionId, token).ConfigureAwait(false);
            }
            next = next with { Revision = checked(current.Revision + 1) };
            token.ThrowIfCancellationRequested();
            // The Worker owns the commit once dispatched. If its storage reply
            // is lost, force a new read before accepting another revision.
            try
            {
                await state.SetValueAsync(Key, JsonSerializer.Serialize(next),
                    changed is null ? token : CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                _current = null;
                changed?.Invoke(null);
                if (current.Selection.WorkspaceId != next.Selection.WorkspaceId) workspaceChanged?.Invoke();
                throw;
            }
            _current = next;
            changed?.Invoke(next);
            if (current.Selection.WorkspaceId != next.Selection.WorkspaceId) workspaceChanged?.Invoke();
            return next;
        }
        finally { _gate.Release(); }
    }

    // The catalog also serves other Workers. A cleared selection in a saved
    // preference record must never fall back to the old Desktop workspace.
    internal static async ValueTask<string?> ReadWorkspaceAsync(IPackageKeyValueStore state, CancellationToken token)
        => await ReadSavedAsync(state, token).ConfigureAwait(false) is { } saved
            ? saved.Selection.WorkspaceId
            : Normalize(await state.GetValueAsync(WorkspaceProfileId.SelectionKey, token).ConfigureAwait(false));

    private static async ValueTask<AgentChatPreferences?> ReadSavedAsync(IPackageKeyValueStore state, CancellationToken token)
        => await state.GetValueAsync(Key, token).ConfigureAwait(false) is { } json
            ? JsonSerializer.Deserialize<AgentChatPreferences>(json)
                ?? throw new AgentOwnerOperationException("The saved chat preferences are invalid.")
            : null;

    private async ValueTask<AgentChatPreferences> LoadAsync(CancellationToken token)
    {
        if (_current is not null) return _current;
        if (await ReadSavedAsync(state, token).ConfigureAwait(false) is { } saved)
            return _current = saved with { RuntimeInstanceId = instanceId };

        // Existing installations keep the previous App preferences on first use.
        var profile = await state.GetValueAsync("agent.chat.selectedProfileId", token).ConfigureAwait(false);
        var workspace = await state.GetValueAsync(WorkspaceProfileId.SelectionKey, token).ConfigureAwait(false);
        var enter = await state.GetValueAsync("agent.chat.sendOnEnter", token).ConfigureAwait(false);
        var id = Normalize(workspace);
        var session = id is null ? null : await RememberedSessionAsync(id, token).ConfigureAwait(false);
        return _current = new(instanceId, 0, new(Normalize(profile), id, session),
            enter is null || bool.TryParse(enter, out var enabled) && enabled);
    }

    internal Task RememberAsync(string id, Guid? session, CancellationToken token)
        => session is { } value ? state.SetValueAsync(SessionKey(id), value.ToString("N"), token)
            : state.DeleteValueAsync(SessionKey(id), token);

    private static string? Normalize(string? id) => string.IsNullOrWhiteSpace(id) || id.Length > 4096 ? null : id.Trim();
    private static string SessionKey(string workspaceId) => CurrentPackageStorageKey.Create("agent.chat.selected-session", 1, workspaceId);
    private async ValueTask<Guid?> RememberedSessionAsync(string id, CancellationToken token)
        => Guid.TryParse(await state.GetValueAsync(SessionKey(id), token).ConfigureAwait(false), out var session) ? session : null;
}
