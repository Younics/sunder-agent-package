using Sunder.Package.Agent.Contracts.Models;
using Sunder.Sdk.Rpc;

namespace Sunder.Package.Agent.Tools.Files;

internal sealed partial class ScopedInstructionContextService
{
    private static async ValueTask<(AgentScopedInstructionDiscoveryResult Result, ScopedInstructionPendingProbe[] Blocked)> DiscoverBatchedAsync(
        FileExecutionTarget target,
        AgentExecutionTargetContext context,
        IReadOnlyList<AgentScopedInstructionProbe> required,
        IReadOnlyList<ScopedInstructionPendingProbe> pending,
        CancellationToken cancellationToken)
    {
        var probes = required.Concat(pending.Select(p => p.ToProbe())).DistinctBy(ProbeKey).ToArray();
        if (probes.Length == 0)
        {
            throw new InvalidOperationException("Scoped instruction discovery requires at least one probe.");
        }

        string? targetFingerprint = null;
        string? scopeFingerprint = null;
        var scopes = new List<AgentScopedInstructionScope>();
        var blocked = new List<ScopedInstructionPendingProbe>();
        var blockedDirectories = new HashSet<string>(StringComparer.Ordinal);
        // Keep repeated, JSON-escaped ancestor documents well under the
        // standard RPC value budget, even for a full 64-path preflight.
        foreach (var batch in probes.Chunk(16))
        {
            AgentScopedInstructionDiscoveryResult result;
            try
            {
                result = await target.Service.DiscoverInstructionsAsync(new()
                { Context = context, Request = new() { Probes = batch } }, cancellationToken).ConfigureAwait(false);
            }
            catch (SunderRpcException ex) when (ex.Error is { Kind: SunderRpcErrorKind.Unavailable, Code: "rpc.provider.handler-fault" })
            {
                throw new InvalidOperationException("The execution target could not verify the applicable AGENTS.md files. Check their size and accessibility.", ex);
            }
            var refused = result.Scopes.Where(scope => scope.WasTruncated).ToArray();
            if (result.WasTruncated && refused.Length > 0 && result.ProcessedProbeCount == batch.Length)
            {
                foreach (var scope in refused)
                {
                    // A previously withheld, unclaimed path may remain blocked. Never
                    // waive a root, established claim, current access or mutation.
                    var matches = batch.Where(p => p.Path == scope.RequestedPath).ToArray();
                    if (matches.Length != 1 || required.Any(p => p.Path == scope.RequestedPath)
                        || scope.Documents.Count != 0 || scope.OmittedAncestorCount != 0
                        || result.Scopes.Count(s => s.RequestedPath == scope.RequestedPath) != 1)
                        throw new InvalidOperationException($"Cannot verify AGENTS.md for '{scope.TargetDirectory}'. Check the {MaxDocumentChars}-character document and {MaxRenderedChars}-character scope limits.");
                    blocked.Add(ScopedInstructionPendingProbe.FromProbe(matches[0]));
                    blockedDirectories.Add(scope.TargetDirectory);
                }
                result = result with { Scopes = result.Scopes.Where(scope => !scope.WasTruncated).ToArray(), WasTruncated = false };
            }
            ValidateCompleteDiscovery(result, batch.Length);
            targetFingerprint ??= result.TargetFingerprint;
            scopeFingerprint ??= result.ScopeFingerprint;
            if (!string.Equals(targetFingerprint, result.TargetFingerprint, StringComparison.Ordinal)
                || !string.Equals(scopeFingerprint, result.ScopeFingerprint, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The execution target changed during scoped instruction discovery.");
            }
            scopes.AddRange(result.Scopes);
        }

        var mergedScopes = scopes
            .GroupBy(scope => scope.TargetDirectory, StringComparer.Ordinal)
            .Select(group =>
            {
                var selected = group.First();
                if (blockedDirectories.Contains(selected.TargetDirectory)
                    || group.Any(scope => !string.Equals(scope.ScopeRoot, selected.ScopeRoot, StringComparison.Ordinal)
                                       || !HaveSameDocuments(scope.Documents, selected.Documents)))
                {
                    throw new InvalidOperationException("Scoped instruction aliases resolved to inconsistent canonical scope data.");
                }
                return selected;
            })
            .ToArray();
        return (new AgentScopedInstructionDiscoveryResult
        {
            TargetFingerprint = targetFingerprint!, ScopeFingerprint = scopeFingerprint!, Scopes = mergedScopes, WasTruncated = false,
            ProcessedProbeCount = probes.Length - blocked.Count,
        }, blocked.ToArray());
    }

    private static void ValidateCompleteDiscovery(
        AgentScopedInstructionDiscoveryResult result,
        int expectedProbeCount)
    {
        if (result.ProcessedProbeCount != expectedProbeCount
            || result.WasTruncated
            || result.Scopes.Any(scope => scope.WasTruncated || scope.OmittedAncestorCount != 0)
            || result.Scopes.SelectMany(scope => scope.Documents).Any(document => !IsValidDocument(document)))
        {
            throw new InvalidOperationException("Scoped instruction discovery returned partial, duplicate, or invalid scope data.");
        }
        if (result.TargetFingerprint is not { Length: 64 }
            || result.ScopeFingerprint is not { Length: 64 })
        {
            throw new InvalidOperationException("Scoped instruction discovery returned invalid target identity data.");
        }

        foreach (var scope in result.Scopes)
        {
            if (scope.Documents.Select(document => document.Path).Distinct(StringComparer.Ordinal).Count() != scope.Documents.Count)
            {
                throw new InvalidOperationException("Scoped instruction discovery returned duplicate document paths.");
            }
        }
    }

    private static bool HaveSameDocuments(
        IReadOnlyList<AgentScopedInstructionDocument> left,
        IReadOnlyList<AgentScopedInstructionDocument> right)
        => left.Count == right.Count
           && left.OrderBy(document => document.Path, StringComparer.Ordinal)
               .Zip(right.OrderBy(document => document.Path, StringComparer.Ordinal))
               .All(pair => string.Equals(pair.First.Path, pair.Second.Path, StringComparison.Ordinal)
                            && string.Equals(pair.First.ContentHash, pair.Second.ContentHash, StringComparison.Ordinal));
}
