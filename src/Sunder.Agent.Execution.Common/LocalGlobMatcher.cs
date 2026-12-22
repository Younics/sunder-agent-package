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
        return new(ExpandBraces(normalized, budget).ToArray(), posixPaths, FileSearchRequestValidation.IsDirectoryGlob(pattern), includeHidden);
    }

    internal sealed class CompiledPattern(string[] patterns, bool posixPaths, bool directoriesOnly, bool includeHidden = true)
    {
        internal bool DirectoriesOnly => directoriesOnly;

        internal bool Matches(string relativePath, LocalGlobMatchBudget budget)
            => patterns.Any(pattern => MatchesPattern(pattern.TrimEnd('/'), NormalizeSeparators(relativePath, posixPaths).TrimStart('/'),
                budget, descendants: false, anchored: pattern.EndsWith('/'), includeHidden));

        internal bool MayMatchDescendants(string relativeDirectory, LocalGlobMatchBudget budget)
            => patterns.Any(pattern => MatchesPattern(pattern.TrimEnd('/'), NormalizeSeparators(relativeDirectory, posixPaths).TrimStart('/'),
                budget, descendants: true, anchored: pattern.EndsWith('/'), includeHidden));
    }

    private static string NormalizeSeparators(string value, bool posixPaths)
        => !posixPaths && OperatingSystem.IsWindows()
            ? value.Replace('\\', '/')
            : value;

    private static bool MatchesPattern(string pattern, string path, LocalGlobMatchBudget budget, bool descendants = false, bool anchored = false, bool includeHidden = true)
    {
        pattern = pattern.StartsWith("./", StringComparison.Ordinal) ? pattern[2..] : pattern.TrimStart('/');
        // **/name needs only the basename plus the visibility of the ancestors.
        // Avoid exploring every possible split of the recursive prefix.
        var recursiveLeaf = pattern.StartsWith("**/", StringComparison.Ordinal) && pattern.LastIndexOf('/') == 2;
        if (recursiveLeaf || !anchored && !pattern.Contains('/', StringComparison.Ordinal))
        {
            budget.CheckCancellation();
            var name = path.AsSpan(path.LastIndexOf('/') + 1);
            if (!includeHidden && path.Length > name.Length)
            {
                var parent = path.AsSpan(0, path.Length - name.Length);
                if (parent[0] == '.' || parent.Contains("/.", StringComparison.Ordinal)) return false;
            }
            if (descendants) return includeHidden || !name.StartsWith(".");
            var leaf = recursiveLeaf ? pattern.AsSpan(3) : pattern.AsSpan();
            return (!recursiveLeaf || !name.IsEmpty)
                && (includeHidden || !name.StartsWith(".") || leaf.StartsWith("."))
                && MatchesSegment(leaf, name, budget);
        }

        var patternSegments = CollapseRecursiveWildcards(
            pattern.Split('/', StringSplitOptions.RemoveEmptyEntries));
        var pathSegments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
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
        // These forms can be decided with one ordinal comparison/search. Charge one
        // state per decision; branching expressions still share the full search budget.
        var literal = pattern.Trim('*');
        if (literal.IndexOfAny('*', '?') < 0)
        {
            budget.Visit();
            if (literal.Length == pattern.Length) return value.SequenceEqual(literal);
            if (pattern[0] != '*') return value.StartsWith(literal, StringComparison.Ordinal);
            if (pattern[^1] != '*') return value.EndsWith(literal, StringComparison.Ordinal);
            return value.Contains(literal, StringComparison.Ordinal);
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

        internal void CheckCancellation() => cancellationToken.ThrowIfCancellationRequested();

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
