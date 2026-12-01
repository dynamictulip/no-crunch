namespace NoCrunch.Engine.Selection;

/// <summary>A run of lines in the old text, 1-based and inclusive. An insertion between old lines n and n+1 is the span (n, n+1).</summary>
public readonly record struct LineSpan(int First, int Last);

/// <summary>Which lines of the old text an edit touched.</summary>
public static class LineDiff
{
    /// <summary>Above this many cells the middle is not aligned line by line: it is reported as one span.</summary>
    private const long MaxCells = 4_000_000;

    public static IReadOnlyList<LineSpan> ChangedOldSpans(string oldText, string newText)
    {
        var old = Lines(oldText);
        var @new = Lines(newText);
        int n = old.Length, m = @new.Length;

        var prefix = 0;
        while (prefix < n && prefix < m && old[prefix] == @new[prefix]) prefix++;
        var suffix = 0;
        while (suffix < n - prefix && suffix < m - prefix && old[n - 1 - suffix] == @new[m - 1 - suffix]) suffix++;

        // Matched (old, new) line pairs, 1-based, with sentinels at both ends; only the gaps between them matter.
        // Run: the pair ends a stretch of lines known equal to the previous pair's, so there is no gap before it.
        var matches = new List<(int Old, int New, bool Run)> { (0, 0, false) };
        if (prefix > 0) matches.Add((prefix, prefix, true));
        matches.AddRange(MiddleMatches(old, @new, prefix, n - suffix, m - suffix).Select(p => (p.Old, p.New, false)));
        if (suffix > 0) matches.Add((n - suffix + 1, m - suffix + 1, false));
        matches.Add((n + 1, m + 1, suffix > 0));

        var spans = new List<LineSpan>();
        for (var i = 1; i < matches.Count; i++)
        {
            if (matches[i].Run) continue;
            var (o1, n1, _) = matches[i - 1];
            var (o2, n2, _) = matches[i];
            if (o2 - o1 > 1) spans.Add(new LineSpan(o1 + 1, o2 - 1));
            else if (n2 - n1 > 1) spans.Add(new LineSpan(o1, o2));
        }
        return spans;
    }

    private static string[] Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>Longest common subsequence of old[from..oldEnd) and new[from..newEnd), as 1-based pairs.</summary>
    private static IEnumerable<(int Old, int New)> MiddleMatches(string[] old, string[] @new, int from, int oldEnd, int newEnd)
    {
        int a = oldEnd - from, b = newEnd - from;
        if (a == 0 || b == 0 || (long)(a + 1) * (b + 1) > MaxCells) return [];
        var lcs = new int[a + 1, b + 1];
        for (var i = a - 1; i >= 0; i--)
            for (var j = b - 1; j >= 0; j--)
                lcs[i, j] = old[from + i] == @new[from + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var pairs = new List<(int, int)>();
        for (int i = 0, j = 0; i < a && j < b;)
        {
            if (old[from + i] == @new[from + j]) { pairs.Add((from + i + 1, from + j + 1)); i++; j++; }
            else if (lcs[i + 1, j] >= lcs[i, j + 1]) i++;
            else j++;
        }
        return pairs;
    }
}
