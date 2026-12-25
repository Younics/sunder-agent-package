namespace Sunder.Agent.Execution.Common;

internal static class LocalGlobMatcher
{
    private const int MaxBraceExpansions = FileSearchRequestValidation.MaxBraceExpansions;
    private const int MaxMatchStates = 65_536;

    public static bool Matches(string pattern, string relativePath, CancellationToken cancellationToken = default)
        => Compile(pattern, new LocalGlobMatchBudget(cancellationToken), !OperatingSystem.IsWindows())
            .MatchPath(relativePath).Matches;

    internal static CompiledPattern Compile(string pattern, LocalGlobMatchBudget budget, bool posixPaths, bool includeHidden = true)
        => new(pattern, budget, posixPaths, includeHidden);

    // A search walks depth first. Keep the possible next segments of each
    // alternative at each open directory, reusing the child list for siblings.
    // No entry needs to split and match its entire ancestry again.
    internal sealed class CompiledPattern
    {
        private readonly record struct Position(string[] Parts, int Index);
        private readonly List<List<Position>> _levels = [[]];
        private readonly LocalGlobMatchBudget _budget;
        private readonly bool _posixPaths;
        private readonly bool _includeHidden;
        internal bool DirectoriesOnly { get; }

        internal CompiledPattern(string pattern, LocalGlobMatchBudget budget, bool posixPaths, bool includeHidden)
        {
            _budget = budget;
            _posixPaths = posixPaths;
            _includeHidden = includeHidden;
            DirectoriesOnly = FileSearchRequestValidation.IsDirectoryGlob(pattern);
            foreach (var alternative in ExpandBraces(NormalizeSeparators(pattern.Trim()), budget))
            {
                var text = alternative.StartsWith("./", StringComparison.Ordinal) ? alternative[2..] : alternative;
                var parts = CollapseRecursiveWildcards(text.Split('/', StringSplitOptions.RemoveEmptyEntries));
                // A bare filename matches at any depth. A trailing slash anchors
                // a one-segment directory pattern (e.g. */) to the current root.
                if (parts.Count == 1 && parts[0] != "**" && !alternative.EndsWith('/')) parts.Insert(0, "**");
                Add(_levels[0], parts.ToArray(), 0);
            }
        }

        private string NormalizeSeparators(string value)
            => !_posixPaths && OperatingSystem.IsWindows() ? value.Replace('\\', '/') : value;

        internal (bool Matches, bool Descend) MatchPath(string path)
        {
            var depth = 0;
            (bool Matches, bool Descend) result = default;
            foreach (var name in NormalizeSeparators(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
                result = MatchEntry(depth++, name);
            return result;
        }

        internal (bool Matches, bool Descend) MatchEntry(int depth, string name)
        {
            _budget.CheckCancellation();
            if (depth + 1 == _levels.Count) _levels.Add([]);
            var child = _levels[depth + 1];
            child.Clear();
            var matches = false;
            var hidden = !_includeHidden && name.StartsWith('.');
            foreach (var (parts, index) in _levels[depth])
            {
                var segment = parts[index];
                _budget.Compare();
                if (hidden && !segment.StartsWith('.')) continue;
                if (segment == "**")
                    matches |= Add(child, parts, index);
                else if (MatchesSegment(segment, name, _budget))
                    matches |= Add(child, parts, index + 1);
            }
            return (matches, child.Count != 0);
        }

        private static bool Add(List<Position> positions, string[] parts, int index)
        {
            // ** can consume a level or skip straight to the next segment.
            // Positions arrive in order, so overlapping ** paths can be merged
            // without retaining a visited set for every possible path split.
            while (index < parts.Length)
            {
                if (positions.Count != 0 && positions[^1].Parts == parts && positions[^1].Index >= index) return false;
                positions.Add(new(parts, index));
                if (parts[index++] != "**") return false;
            }
            return true;
        }
    }

    private static bool MatchesSegment(ReadOnlySpan<char> pattern, ReadOnlySpan<char> value, LocalGlobMatchBudget budget)
    {
        // Without '?' each literal between stars can take its earliest possible
        // position. Reserve the suffix first so duplicate literals cannot overlap.
        if (!pattern.Contains('?'))
        {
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

        // A '?' consumes exactly one character. Once we reach a later star,
        // it can absorb any extra text an earlier one might have consumed.
        // Retry only the most recent star, without allocating a search graph.
        const int comparisonWidth = 64;
        var token = 0;
        var offset = 0;
        var afterStar = -1;
        var starEnd = 0;
        var work = 0;
        while (offset < value.Length)
        {
            // Charge short masks in bounded blocks, including repeated text
            // comparisons. Long masks retain the per-state complexity limit.
            if (pattern.Length > comparisonWidth) budget.Visit();
            else if (++work == comparisonWidth)
            {
                budget.Compare();
                work = 0;
            }

            if (token < pattern.Length && pattern[token] == '*')
            {
                afterStar = ++token;
                starEnd = offset;
            }
            else if (token < pattern.Length && (pattern[token] == '?' || pattern[token] == value[offset]))
            {
                token++;
                offset++;
            }
            else if (afterStar >= 0)
            {
                token = afterStar;
                offset = ++starEnd;
            }
            else return false;
        }
        return pattern[token..].TrimStart('*').IsEmpty;
    }

    private static List<string> CollapseRecursiveWildcards(IEnumerable<string> segments)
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
