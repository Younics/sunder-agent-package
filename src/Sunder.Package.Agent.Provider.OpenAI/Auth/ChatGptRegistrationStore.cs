using System.Diagnostics;
using System.Text.Json;
using Sunder.Sdk.Abstractions;

namespace Sunder.Package.Agent.Provider.OpenAI.Auth;

// The host atomically replaces this protected document. The selected registration and
// its credentials therefore cannot come from different sign-ins, even after a crash.
internal sealed class ChatGptRegistrationStore(IPackageContext context)
{
    private const string SecretKey = "auth.chatgpt.registrations.v1";

    public async Task<ChatGptRegistrations?> ReadAsync(CancellationToken token)
    {
        var json = await context.Secrets.GetSecretAsync(SecretKey, token);
        if (json is null) return null;
        return JsonSerializer.Deserialize<ChatGptRegistrations>(json)
            ?? throw new InvalidDataException("The saved ChatGPT registrations could not be read.");
    }

    public Task SaveAsync(ChatGptRegistrations registrations, CancellationToken token)
        => context.Secrets.SetSecretAsync(SecretKey, JsonSerializer.Serialize(registrations), token);

    // Overlapping worker generations must not exchange the same rotating refresh
    // token. Only the lock lives in the role workspace; it contains no credentials.
    public async Task<FileStream> LockAsync(CancellationToken token)
    {
        var path = context.Storage.RoleLocalWorkspace.GetLocalPath("chatgpt-registration.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var started = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (started.Elapsed < TimeSpan.FromSeconds(45))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), token);
            }
        }
    }
}

internal sealed record ChatGptRegistrations(
    string HostId, string? ActiveClientId, long AuthorizationRevision, ChatGptRegistration[] Accounts)
{
    internal ChatGptRegistration? Find(string? clientId)
        => Accounts.SingleOrDefault(account => account.ClientId == clientId);

    internal ChatGptRegistrations WithAccount(ChatGptRegistration account)
        => this with { Accounts = Find(account.ClientId) is null ? [.. Accounts, account]
            : Accounts.Select(existing => existing.ClientId == account.ClientId ? account : existing).ToArray() };

    public override string ToString() => "Protected ChatGPT registrations";
}

internal sealed record ChatGptRegistration(string ClientId, string Subject, string? Email, ChatGptTokenSet? Tokens)
{
    public override string ToString() => "Protected ChatGPT registration";
}

internal sealed record ChatGptTokenSet(
    string IdToken, string AccessToken, string? RefreshToken, string[] Scopes,
    DateTimeOffset ExpiresAtUtc, DateTimeOffset? EarliestRefreshAtUtc)
{
    internal bool CanUsePlan => Scopes.Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal)
        && Scopes.Contains("resource.invoke", StringComparer.Ordinal);
    public override string ToString() => "Protected ChatGPT credentials";
}
