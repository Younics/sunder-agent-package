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

    internal static IReadOnlyList<(string Name, string Path)> NormalizeFiles(string entry, IReadOnlyList<string> assets, string? assetPathBase)
    {
        if (!IsRelativePath(entry) || ContentType(entry) != "text/html")
            throw new ArgumentException("Preview needs a workspace-relative .html or .htm file.");
        if (assetPathBase is not (null or "entry" or "workspace"))
            throw new ArgumentException("Preview assetPathBase must be 'entry' or 'workspace'.");
        if (assets.Count > 24)
            throw new ArgumentException("List up to 24 distinct relative HTML, CSS, JS or JSON asset paths beside the entry file.");

        var directory = entry[..(entry.LastIndexOf('/') + 1)];
        var entryName = entry[directory.Length..];
        var names = new HashSet<string>(StringComparer.Ordinal) { entryName };
        var files = new List<(string Name, string Path)> { (entryName, entry) };
        foreach (var asset in assets)
        {
            if (!IsRelativePath(asset) || ContentType(asset) is null)
                throw new ArgumentException("Preview assets must be relative HTML, CSS, JS or JSON paths.");
            var name = asset;
            if (assetPathBase == "workspace")
            {
                if (!asset.StartsWith(directory, StringComparison.Ordinal))
                    throw new ArgumentException("Workspace-relative preview assets must be inside the HTML file's directory.");
                name = asset[directory.Length..];
            }
            if (!names.Add(name))
                throw new ArgumentException("Preview assets must be distinct and must not duplicate the HTML entry file.");
            files.Add((name, directory + name));
        }
        return files;
    }

    private static bool HasFileContext(AgentToolExecutionContext invocation)
        => invocation.Workspace is { } workspace && invocation.ExecutionBinding is { IsEnabled: true } binding
            && binding.WorkspaceId == workspace.WorkspaceId && invocation.ResourceOperation is not null;

    private static AgentExecutionTargetContext FileContext(AgentToolExecutionContext invocation, int index)
        => new()
        {
            SessionId = invocation.SessionId, ProfileId = invocation.ProfileId, Workspace = invocation.Workspace!, Binding = invocation.ExecutionBinding!,
            ExpectedConfigurationGeneration = invocation.ExecutionTargetConfigurationGeneration,
            AllowOutsideConfiguredScope = false, ApprovedResourceReferences = invocation.ApprovedResourceReferences,
            ApprovedResourceClaims = invocation.ApprovedResourceClaims.Where(claim => claim.ResourceIndex == index).ToArray(),
            ApprovedResourceCapabilities = [], CapturePostMutationResource = false,
            ResourceOperation = invocation.ResourceOperation! with { ActionId = "browser.use", ResourceIndex = index, CanIssueOutsideAuthority = false, AuthorityUseCount = 1 },
        };

    internal static async Task<AgentPermissionRequest> PlanAsync(BrowserCommand command, AgentToolExecutionContext invocation,
        AgentPermissionRequest permission, CancellationToken token)
    {
        if (!HasFileContext(invocation) || invocation.ExecutionTarget is not { } target)
            return BrowserToolSource.DenyPermission(invocation, "Preview requires the current workspace's enabled execution target.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, target.RetirementToken);
        await target.EnsureCurrentAsync(linked.Token);
        var claims = new List<AgentResourceClaim>();
        var references = new List<string>();
        var bases = new HashSet<AgentPermissionScopeClassificationBasis>();
        foreach (var (_, path) in command.PreviewFiles)
        {
            var index = claims.Count;
            var resource = await target.Service.ResolveFileAsync(new() { Context = FileContext(invocation, index), Path = path }, linked.Token);
            if (!resource.Exists || resource.ResourceKind != "file" || resource.PermissionBoundaryId != "configured-scope"
                || resource.ResourceClaim is not { ConfiguredRoot: not null, TargetExists: true } claim || claim.ResourceIndex != index)
            {
                var message = $"Preview could not verify '{path}' as a file in the selected workspace.";
                if (index != 0 && command.AssetPathBase != "workspace")
                    message += " Give asset paths relative to the HTML file, or set assetPathBase to 'workspace'.";
                return BrowserToolSource.DenyPermission(invocation, message);
            }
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
        if (!HasFileContext(invocation) || invocation.ExecutionTarget is not { } target)
            throw new InvalidOperationException("Preview requires the current workspace's enabled execution target.");
        if (invocation.ApprovedResourceClaims.Count != command.PreviewFiles.Count)
            throw new InvalidOperationException("Preview requires approval for each file.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, target.RetirementToken);
        await target.EnsureCurrentAsync(linked.Token);
        var preview = new BrowserPreview();
        var size = 0L;
        foreach (var (name, path) in command.PreviewFiles)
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
