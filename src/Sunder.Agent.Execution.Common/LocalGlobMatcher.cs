namespace Sunder.Agent.Execution.Common;

internal static class LocalGlobMatcher
{
    private const int MaxBraceExpansions = FileSearchRequestValidation.MaxBraceExpansions;
    private const int MaxMatchStates = 65_536;

    public static bool Matches(
        string pattern,
        string relativePath,
        CancellationToken cancellationToken = default)
        => Matches(
            pattern,
            relativePath,
            new LocalGlobMatchBudget(cancellationToken),
            posixPaths: !OperatingSystem.IsWindows());

    internal static bool Matches(
        string pattern,
        string relativePath,
        LocalGlobMatchBudget budget,
        bool posixPaths)
        => Compile(pattern, budget, posixPaths).Matches(relativePath, budget);

    internal static CompiledPattern Compile(string pattern, LocalGlobMatchBudget budget, bool posixPaths, bool includeHidden = true)
    {
        var normalized = NormalizeSeparators(pattern.Trim(), posixPaths);
        return new(ExpandBraces(normalized, budget).Select(Alternative.Parse).ToArray(),
            posixPaths, FileSearchRequestValidation.IsDirectoryGlob(pattern), includeHidden);
    }

    internal sealed class CompiledPattern(Alternative[] patterns, bool posixPaths, bool directoriesOnly, bool includeHidden)
    {
        internal bool DirectoriesOnly => directoriesOnly;

        internal bool Matches(string relativePath, LocalGlobMatchBudget budget)
            => Evaluate(relativePath, budget, descendants: false);

        internal bool MayMatchDescendants(string relativeDirectory, LocalGlobMatchBudget budget)
            => Evaluate(relativeDirectory, budget, descendants: true);

        private bool Evaluate(string path, LocalGlobMatchBudget budget, bool descendants)
        {
            budget.CheckCancellation();
            path = NormalizeSeparators(path, posixPaths).TrimStart('/');
            string[]? segments = null;
            foreach (var pattern in patterns)
            {
                if (pattern.Leaf is { } leaf)
                {
                    var rest = path.AsSpan();
                    if (pattern.Prefix is { } prefix)
                    {
                        budget.Compare();
                        if (!rest.StartsWith(prefix, StringComparison.Ordinal))
                        {
                            if (descendants && prefix.StartsWith(path + "/", StringComparison.Ordinal)) return true;
                            continue;
                        }
                        rest = rest[prefix.Length..];
                    }
                    var name = rest[(rest.LastIndexOf('/') + 1)..];
                    if (!includeHidden && rest.Length > name.Length)
                    {
                        var parent = rest[..^name.Length];
                        if (parent[0] == '.' || parent.Contains("/.", StringComparison.Ordinal)) continue;
                    }
                    if (descendants)
                    {
                        if (includeHidden || !name.StartsWith(".")) return true;
                    }
                    else if ((includeHidden || !name.StartsWith(".") || leaf.StartsWith('.'))
                             && MatchesSegment(leaf, name, budget)) return true;
                    continue;
                }
                segments ??= path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (MatchesPattern(pattern.Segments, segments, budget, descendants, includeHidden)) return true;
            }
            return false;
        }
    }

    // A literal prefix followed by **/name only needs a prefix and a basename
    // check, irrespective of directory depth. Do the pattern work once per search.
    internal sealed record Alternative(IReadOnlyList<string> Segments, string? Prefix, string? Leaf)
    {
        internal static Alternative Parse(string value)
        {
            var anchored = value.EndsWith('/');
            var pattern = value.StartsWith("./", StringComparison.Ordinal) ? value[2..] : value.TrimStart('/');
            var segments = CollapseRecursiveWildcards(pattern.Split('/', StringSplitOptions.RemoveEmptyEntries));
            if (segments.Count == 1 && !anchored) return new(segments, null, segments[0]);
            if (segments.Count >= 2 && segments[^2] == "**"
                && segments.Take(segments.Count - 2).All(s => s.AsSpan().IndexOfAny('*', '?') < 0))
            {
                var prefix = segments.Count == 2 ? null : string.Join('/', segments.Take(segments.Count - 2)) + "/";
                return new(segments, prefix, segments[^1]);
            }
            return new(segments, null, null);
        }
    }

    private static string NormalizeSeparators(string value, bool posixPaths)
        => !posixPaths && OperatingSystem.IsWindows()
            ? value.Replace('\\', '/')
            : value;

    private static bool MatchesPattern(IReadOnlyList<string> patternSegments, string[] pathSegments,
        LocalGlobMatchBudget budget, bool descendants, bool includeHidden)
    {
        if (!patternSegments.Contains("**"))
        {
            if (descendants ? pathSegments.Length >= patternSegments.Count : pathSegments.Length != patternSegments.Count)
                return false;
            for (var i = 0; i < pathSegments.Length; i++)
            {
                if (!includeHidden && pathSegments[i].StartsWith('.') && !patternSegments[i].StartsWith('.')) return false;
                if (!MatchesSegment(patternSegments[i], pathSegments[i], budget)) return false;
            }
            return true;
        }
        var pending = new Stack<(int Pattern, int Path)>();
        var visited = new HashSet<(int Pattern, int Path)>();
        pending.Push((0, 0));
        while (pending.TryPop(out var state))
        {
            budget.Visit();
            if (!visited.Add(state))
            {
                continue;
            }
            if (descendants && state.Path == pathSegments.Length && state.Pattern < patternSegments.Count)
                return true;
            if (state.Pattern == patternSegments.Count)
            {
                if (!descendants && state.Path == pathSegments.Length)
                {
                    return true;
                }
                continue;
            }

            if (patternSegments[state.Pattern] == "**")
            {
                pending.Push((state.Pattern + 1, state.Path));
                if (state.Path < pathSegments.Length && (includeHidden || !pathSegments[state.Path].StartsWith('.')))
                {
                    pending.Push((state.Pattern, state.Path + 1));
                }
                continue;
            }
            if (state.Path < pathSegments.Length
                && (includeHidden || !pathSegments[state.Path].StartsWith('.') || patternSegments[state.Pattern].StartsWith('.'))
                && MatchesSegment(patternSegments[state.Pattern], pathSegments[state.Path], budget))
            {
                pending.Push((state.Pattern + 1, state.Path + 1));
            }
        }
        return false;
    }

    private static bool MatchesSegment(ReadOnlySpan<char> pattern, ReadOnlySpan<char> value, LocalGlobMatchBudget budget)
    {
        // Without '?' each literal between stars can take its earliest possible
        // position. Reserve the suffix first so duplicate literals cannot overlap.
        if (!pattern.Contains('?'))
        {
            budget.Compare();
            var first = pattern.IndexOf('*');
            if (first < 0) return value.SequenceEqual(pattern);
            var suffix = pattern[(pattern.LastIndexOf('*') + 1)..];
            if (value.Length < first + suffix.Length || !value.StartsWith(pattern[..first], StringComparison.Ordinal)
                || !value.EndsWith(suffix, StringComparison.Ordinal)) return false;
            value = value[first..^suffix.Length];
            pattern = pattern[first..^suffix.Length].Trim('*');
            while (!pattern.IsEmpty)
            {
                budget.Compare();
                var next = pattern.IndexOf('*');
                if (next < 0) return value.Contains(pattern, StringComparison.Ordinal);
                var at = value.IndexOf(pattern[..next], StringComparison.Ordinal);
                if (at < 0) return false;
                value = value[(at + next)..];
                pattern = pattern[next..].TrimStart('*');
            }
            return true;
        }

        var pending = new Stack<(int Pattern, int Value)>();
        var visited = new HashSet<(int Pattern, int Value)>();
        pending.Push((0, 0));
        while (pending.TryPop(out var state))
        {
            budget.Visit();
            if (!visited.Add(state))
            {
                continue;
            }
            if (state.Pattern == pattern.Length)
            {
                if (state.Value == value.Length)
                {
                    return true;
                }
                continue;
            }

            var token = pattern[state.Pattern];
            if (token == '*')
            {
                pending.Push((state.Pattern + 1, state.Value));
                if (state.Value < value.Length)
                {
                    pending.Push((state.Pattern, state.Value + 1));
                }
            }
            else if (state.Value < value.Length
                     && (token == '?' || token == value[state.Value]))
            {
                pending.Push((state.Pattern + 1, state.Value + 1));
            }
        }
        return false;
    }

    private static IReadOnlyList<string> CollapseRecursiveWildcards(IEnumerable<string> segments)
    {
        var collapsed = new List<string>();
        foreach (var segment in segments)
        {
            if (segment == "**" && collapsed.Count > 0 && collapsed[^1] == "**")
            {
                continue;
            }
            collapsed.Add(segment);
        }
        return collapsed;
    }

    private static IEnumerable<string> ExpandBraces(string pattern, LocalGlobMatchBudget budget)
    {
        var pending = new Stack<string>();
        pending.Push(pattern);
        var expansions = 0;
        while (pending.TryPop(out var candidate))
        {
            budget.Visit();
            var open = candidate.IndexOf('{', StringComparison.Ordinal);
            var close = open < 0 ? -1 : candidate.IndexOf('}', open + 1);
            if (open < 0 || close < 0)
            {
                if (++expansions > MaxBraceExpansions)
                {
                    throw new LocalSecurePathException(
                        $"A glob expression exceeds the {MaxBraceExpansions}-expansion limit.");
                }
                yield return candidate;
                continue;
            }

            var options = candidate[(open + 1)..close]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (options.Length == 0)
            {
                yield break;
            }
            for (var index = options.Length - 1; index >= 0; index--)
            {
                pending.Push(candidate[..open] + options[index] + candidate[(close + 1)..]);
            }
        }
    }

    internal sealed class LocalGlobMatchBudget(CancellationToken cancellationToken)
    {
        private int _states;

        // Deterministic comparisons scale with the bounded traversal. They must
        // not spend the much smaller budget reserved for exploring alternatives.
        private int _comparisons;
        internal void CheckCancellation() => cancellationToken.ThrowIfCancellationRequested();
        internal void Compare()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_comparisons > 16 * HostFileSystemLimits.MaxSearchEntries)
                throw new LocalSecurePathException("Glob comparison limit reached. Narrow the path or reduce brace alternatives.");
        }

        public void Visit()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_states > MaxMatchStates)
            {
                throw new LocalSecurePathException(
                    $"A glob search exceeds the aggregate {MaxMatchStates}-state evaluation limit.");
            }
        }
    }
}
