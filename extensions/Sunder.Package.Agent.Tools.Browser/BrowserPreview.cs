using System.Net;
using System.Text;
using PuppeteerSharp;
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;

namespace Sunder.Package.Agent.Tools.Browser;

// A preview is a snapshot of individually read files. Page requests never
// turn into filesystem reads, even when a script constructs a new URL.
internal sealed class BrowserPreview
{
    private const int MaxBytes = 1024 * 1024;
    private readonly Dictionary<string, (string Type, string Content)> _files = new(StringComparer.Ordinal);
    private readonly Uri _origin = new($"https://{Guid.NewGuid():N}.preview.invalid/");
    internal string EntryUrl { get; private set; } = "";
    internal bool ContainsDocument(Uri uri) => _files.TryGetValue(uri.GetLeftPart(UriPartial.Query), out var file) && file.Type == "text/html";

    internal static void ValidatePaths(string entry, IReadOnlyList<string> assets)
    {
        if (!IsRelativePath(entry) || ContentType(entry) != "text/html")
            throw new ArgumentException("Preview needs a workspace-relative .html or .htm file.");
        if (assets.Count > 24 || assets.Any(path => !IsRelativePath(path) || ContentType(path) is null)
            || assets.Append(entry.Split('/')[^1]).Distinct(StringComparer.Ordinal).Count() != assets.Count + 1)
            throw new ArgumentException("List up to 24 distinct relative HTML, CSS, JS or JSON asset paths beside the entry file.");
    }

    private static AgentExecutionTargetContext FileContext(AgentToolExecutionContext invocation, int index)
    {
        if (invocation.Workspace is null || invocation.ExecutionBinding is not { IsEnabled: true } binding
            || binding.WorkspaceId != invocation.Workspace.WorkspaceId || invocation.ResourceOperation is not { } operation)
            throw new InvalidOperationException("Preview requires the current workspace's enabled execution binding.");
        return new AgentExecutionTargetContext
        {
            SessionId = invocation.SessionId, ProfileId = invocation.ProfileId, Workspace = invocation.Workspace, Binding = binding,
            ExpectedConfigurationGeneration = invocation.ExecutionTargetConfigurationGeneration,
            AllowOutsideConfiguredScope = false, ApprovedResourceReferences = invocation.ApprovedResourceReferences,
            ApprovedResourceClaims = invocation.ApprovedResourceClaims.Where(claim => claim.ResourceIndex == index).ToArray(),
            ApprovedResourceCapabilities = [], CapturePostMutationResource = false,
            ResourceOperation = operation with { ActionId = "browser.use", ResourceIndex = index, CanIssueOutsideAuthority = false, AuthorityUseCount = 1 },
        };
    }

    private static IEnumerable<(string Name, string Path)> Files(BrowserCommand command)
    {
        var entry = command.Path!;
        var directory = entry[..(entry.LastIndexOf('/') + 1)];
        yield return (entry[directory.Length..], entry);
        foreach (var name in command.Assets ?? []) yield return (name, directory + name);
    }

    internal static async Task<AgentPermissionRequest> PlanAsync(BrowserCommand command, AgentToolExecutionContext invocation,
        AgentPermissionRequest permission, CancellationToken token)
    {
        var target = invocation.ExecutionTarget ?? throw new InvalidOperationException("Preview requires a selected execution target.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, target.RetirementToken);
        await target.EnsureCurrentAsync(linked.Token);
        var claims = new List<AgentResourceClaim>();
        var references = new List<string>();
        var bases = new HashSet<AgentPermissionScopeClassificationBasis>();
        foreach (var (_, path) in Files(command))
        {
            var index = claims.Count;
            var resource = await target.Service.ResolveFileAsync(new() { Context = FileContext(invocation, index), Path = path }, linked.Token);
            if (!resource.Exists || resource.ResourceKind != "file" || resource.PermissionBoundaryId != "configured-scope"
                || resource.ResourceClaim is not { ConfiguredRoot: not null } claim || claim.ResourceIndex != index)
                throw new InvalidOperationException($"'{path}' is not a verified workspace file.");
            claims.Add(claim);
            references.Add(resource.CanonicalReference);
            bases.Add(resource.ScopeClassificationBasis);
        }
        await target.EnsureCurrentAsync(linked.Token);
        return permission with
        {
            ResourceClaims = claims, ResourceReferences = references,
            ScopeClassificationBasis = bases.Count == 1 ? bases.Single() : AgentPermissionScopeClassificationBasis.Mixed,
        };
    }

    internal static async Task<BrowserPreview> ReadAsync(BrowserCommand command, AgentToolExecutionContext invocation, CancellationToken token)
    {
        var target = invocation.ExecutionTarget ?? throw new InvalidOperationException("Preview requires a selected execution target.");
        if (invocation.ApprovedResourceClaims.Count != 1 + (command.Assets?.Length ?? 0))
            throw new InvalidOperationException("Preview requires approval for each file.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, target.RetirementToken);
        await target.EnsureCurrentAsync(linked.Token);
        var preview = new BrowserPreview();
        var size = 0L;
        foreach (var (name, path) in Files(command))
        {
            var context = FileContext(invocation, preview._files.Count);
            if (context.ApprovedResourceClaims is not [{ ConfiguredRoot: not null, TargetExists: true }])
                throw new InvalidOperationException($"The approved identity for '{path}' is unavailable.");
            var file = await target.Service.ReadFileAsync(new()
            {
                Context = context,
                Request = new() { Path = path, Offset = null, Limit = null },
            }, linked.Token);
            if (file.IsError || file.IsDirectory || file.WasTruncated || file.EndLine < file.TotalLines)
                throw new InvalidOperationException($"Could not read the complete preview file '{path}' within the workspace.");
            size += Encoding.UTF8.GetByteCount(file.Content);
            if (size > MaxBytes) throw new InvalidOperationException("Preview files together exceed 1 MiB.");
            var url = new Uri(preview._origin, string.Join('/', name.Split('/').Select(Uri.EscapeDataString))).AbsoluteUri;
            preview._files.Add(url, (ContentType(name)!, file.Content));
            if (preview.EntryUrl.Length == 0) preview.EntryUrl = url;
        }
        await target.EnsureCurrentAsync(linked.Token);
        return preview;
    }

    internal Task RespondAsync(IRequest request)
    {
        if (request.Method != HttpMethod.Get || !_files.TryGetValue(request.Url, out var file))
            return request.AbortAsync();
        return request.RespondAsync(new()
        {
            Status = HttpStatusCode.OK, Body = file.Content, ContentType = file.Type + "; charset=utf-8",
            Headers = new Dictionary<string, object>
            {
                ["Content-Security-Policy"] = "sandbox allow-scripts allow-same-origin; default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; worker-src 'none'; connect-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
                ["X-Content-Type-Options"] = "nosniff", ["Referrer-Policy"] = "no-referrer", ["Cache-Control"] = "no-store",
            },
        });
    }

    private static bool IsRelativePath(string? path) => path is { Length: > 0 and <= 512 }
        && path.IndexOfAny(['\\', ':', '?', '#', '%']) < 0 && !path.Any(char.IsControl)
        && path.Split('/').All(part => !string.IsNullOrWhiteSpace(part) && part is not ("." or ".."));

    private static string? ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html", ".css" => "text/css", ".js" or ".mjs" => "text/javascript",
        ".json" => "application/json", _ => null,
    };
}
