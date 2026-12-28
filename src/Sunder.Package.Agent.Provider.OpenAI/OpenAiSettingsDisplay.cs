using System.Text.Json;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Provider.OpenAI;

// Presentation cache only. The Worker owns credentials and payer selection;
// the billing mode and utility model remain in their schema-backed settings.
[SunderPackageCodeRole(SunderPackageCodeRole.App)]
internal sealed record OpenAiSettingsDisplay(OpenAiChatGptAccountOption[] Accounts, string? ActiveClientId,
    bool? HasKey, OpenAiPlanModelOption[]? PlanModels, bool CheckUnavailable = false)
{
    internal const string Key = "openai.settings.display.v1";
    internal static OpenAiSettingsDisplay Empty { get; } = new([], null, null, null);

    internal static async Task<OpenAiSettingsDisplay> ReadAsync(IPackageContext context, CancellationToken token)
    {
        // Paired views run in WebAssembly without raw package storage. The
        // first refresh gets account labels and credential presence from the Worker.
        if (OperatingSystem.IsBrowser()) return Empty;
        var json = await context.Storage.State.GetValueAsync(Key, token);
        if (json is null) return Empty;
        try
        {
            var saved = JsonSerializer.Deserialize<OpenAiSettingsDisplay>(json);
            if (saved?.Accounts is not null && saved.Accounts.All(a => a is { ClientId.Length: > 0, Label.Length: > 0 })
                && saved.PlanModels?.All(m => m is { ModelId.Length: > 0, Label.Length: > 0 }) != false)
                return saved;
        }
        catch (JsonException) { /* The Worker rebuilds a missing or obsolete display cache after presentation. */ }
        return Empty;
    }

    internal Task SaveAsync(IPackageContext context, CancellationToken token)
        => OperatingSystem.IsBrowser()
            ? Task.CompletedTask
            : context.Storage.State.SetValueAsync(Key, JsonSerializer.Serialize(this), token);
}
