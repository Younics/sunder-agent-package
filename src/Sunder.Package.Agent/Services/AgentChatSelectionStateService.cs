using Sunder.Package.Agent.Shared.Storage;
using Sunder.Package.Agent.Contracts.Models;
using AgentServices = Sunder.Generated.Packages.Younics_Ai_Agent_Services;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Services;

public sealed class AgentChatSelectionStateService
{
    private const string SelectedWorkspaceIdKey = WorkspaceProfileId.SelectionKey;
    private readonly AgentServices.IAgentProfileService? _profiles;
    private string? _announcedWorkspace;
    private bool _announced;
    private const string SelectedProfileIdKey = "agent.chat.selectedProfileId";
    private const string SendOnEnterKey = "agent.chat.sendOnEnter";

    private readonly IPackageKeyValueStore _state;
    private readonly SemaphoreSlim _enterPreferenceGate = new(1, 1);
    private volatile bool _sendOnEnter = true;

    public AgentChatSelectionStateService(IPackageContext packageContext)
    {
        _state = packageContext.Storage.State;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    internal AgentChatSelectionStateService(IPackageContext context, AgentServices.IAgentProfileService profiles)
        : this(context) => _profiles = profiles;

    internal event Action<string?>? SelectedWorkspaceChanged;

    // Settings and cached chat views share this App service. The key handler
    // always reads the last persisted value, including after a settings save.
    internal bool SendOnEnter => _sendOnEnter;

    internal async Task LoadSendOnEnterAsync(CancellationToken cancellationToken)
    {
        await _enterPreferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stored = await _state.GetValueAsync(SendOnEnterKey, cancellationToken).ConfigureAwait(false);
            _sendOnEnter = stored is null || bool.TryParse(stored, out var enabled) && enabled;
        }
        finally { _enterPreferenceGate.Release(); }
    }

    internal async Task SaveSendOnEnterAsync(bool enabled, CancellationToken cancellationToken)
    {
        await _enterPreferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_sendOnEnter == enabled) return;
            await _state.SetValueAsync(SendOnEnterKey, enabled.ToString(), cancellationToken).ConfigureAwait(false);
            _sendOnEnter = enabled;
        }
        finally { _enterPreferenceGate.Release(); }
    }

    public async Task<string?> GetSelectedWorkspaceIdAsync(CancellationToken cancellationToken = default)
    {
        return Normalize(await _state.GetValueAsync(SelectedWorkspaceIdKey, cancellationToken));
    }

    public async Task<Guid?> GetSelectedSessionIdAsync(string? workspaceId, CancellationToken cancellationToken = default)
    {
        return GetWorkspaceSessionKey(workspaceId) is { } key
               && Guid.TryParse(Normalize(await _state.GetValueAsync(key, cancellationToken)), out var sessionId)
            ? sessionId
            : null;
    }

    public async Task<string?> GetSelectedProfileIdAsync(CancellationToken cancellationToken = default)
    {
        return Normalize(await _state.GetValueAsync(SelectedProfileIdKey, cancellationToken));
    }

    public async Task SaveSelectedWorkspaceIdAsync(
        string? workspaceId,
        CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(workspaceId);
        if (!await TrySaveOrClearAsync(SelectedWorkspaceIdKey, normalized, cancellationToken))
        {
            return;
        }
        if (_profiles is not null && (!_announced || _announcedWorkspace != normalized))
        {
            try
            {
                await _profiles.InvalidateWorkspaceSelectionAsync(cancellationToken).ConfigureAwait(false);
                _announcedWorkspace = normalized;
                _announced = true;
            }
            catch (Exception ex) when (!Shared.Presentation.PresentationExceptionPolicy.IsFatal(ex))
            {
                // A reconnect or navigation also reads the persisted value.
                _announced = false;
            }
        }
        if (SelectedWorkspaceChanged is not { } changed)
        {
            return;
        }
        foreach (Action<string?> handler in changed.GetInvocationList())
        {
            try
            {
                handler(normalized);
            }
            catch
            {
                // Selection persistence must not fail because a cached view could not refresh.
            }
        }
    }

    public async Task SaveSelectedSessionIdAsync(
        string? workspaceId,
        Guid? sessionId,
        CancellationToken cancellationToken = default)
    {
        var key = GetWorkspaceSessionKey(workspaceId);
        if (key is null)
        {
            return;
        }

        await SaveOrClearAsync(key, sessionId?.ToString("N"), cancellationToken);
    }

    public async Task SaveSelectedProfileIdAsync(string? profileId, CancellationToken cancellationToken = default)
    {
        await SaveOrClearAsync(SelectedProfileIdKey, Normalize(profileId), cancellationToken);
    }

    private async Task SaveOrClearAsync(string key, string? value, CancellationToken cancellationToken)
        => _ = await TrySaveOrClearAsync(key, value, cancellationToken);

    private async Task<bool> TrySaveOrClearAsync(
        string key,
        string? value,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                await _state.DeleteValueAsync(key, cancellationToken);
                return true;
            }

            await _state.SetValueAsync(key, value, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Selection state is a convenience; it must not block chat startup.
            return false;
        }
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? GetWorkspaceSessionKey(string? workspaceId)
    {
        var normalizedWorkspaceId = Normalize(workspaceId);
        return normalizedWorkspaceId is null
            ? null
            : CurrentPackageStorageKey.Create("agent.chat.selected-session", 1, normalizedWorkspaceId);
    }
}
