using NoCrunch.Engine.Coverage;

namespace NoCrunch.Engine.Selection;

/// <summary>A changed source file: its text before this edit (null if it did not exist) and now.</summary>
internal sealed record FileEdit(string RepoRelativePath, string? OldText, string NewText);

/// <summary>Which tests of one test project to run: all of them, or only these test classes.</summary>
internal abstract record TestSelection
{
    public sealed record Whole(string Reason) : TestSelection;

    public sealed record Classes(IReadOnlySet<string> TestClasses) : TestSelection;
}

/// <summary>
/// Chooses the test classes to rerun after an edit, from what the last coverage pass says each test class hit.
/// Whenever the data is missing, out of date or cannot place the edit, it asks for more: the whole test project.
/// </summary>
internal static class TestSelector
{
    /// <param name="pass">The test project's latest coverage pass.</param>
    /// <param name="productionEdits">Edited files of the production projects this test project covers.</param>
    /// <param name="editedTestClasses">Test classes declared in edited test files.</param>
    /// <param name="failingTestClasses">Test classes with a failing test, which always run again.</param>
    /// <param name="currentHash"><see cref="ContentHash"/> of a file as it is now, or null if it is gone.</param>
    public static TestSelection Select(TestProjectPass? pass, IReadOnlyList<FileEdit> productionEdits,
        IReadOnlySet<string> editedTestClasses, IReadOnlySet<string> failingTestClasses, Func<string, string?> currentHash)
    {
        if (pass is null) return Whole("no coverage pass for this test project");
        if (pass.Stale) return Whole("coverage is stale");
        if (pass.ClassRanges is not { } ranges || pass.Classes.Any(c => c.ProductionClasses is null))
            return Whole("the coverage pass has no class data");

        var edited = productionEdits.Select(e => e.RepoRelativePath).ToHashSet(StringComparer.Ordinal);
        foreach (var (file, hash) in pass.FileHashes)
            if (!edited.Contains(file) && currentHash(file) != hash) return Whole($"coverage is out of date for {file}");

        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edit in productionEdits)
        {
            if (!edit.RepoRelativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return Whole($"{edit.RepoRelativePath} is not C#");
            if (edit.OldText is null) return Whole($"{edit.RepoRelativePath} is a new file");
            if (!ranges.TryGetValue(edit.RepoRelativePath, out var inFile)) return Whole($"{edit.RepoRelativePath} was never covered");
            if (!pass.FileHashes.TryGetValue(edit.RepoRelativePath, out var passHash) || ContentHash.Of(edit.OldText) != passHash)
                return Whole($"the previous text of {edit.RepoRelativePath} does not match the coverage pass");

            if (!pass.Executable.TryGetValue(edit.RepoRelativePath, out var executable)) return Whole($"{edit.RepoRelativePath} has no executable lines recorded");
            // Comments and blank lines change nothing for other classes. Any other edit that touches no executable line
            // (a constant, an enum member, an attribute, a signature, a using) can reach callers that never ran this class.
            var inert = SameCode(edit.OldText, edit.NewText);
            foreach (var span in LineDiff.ChangedOldSpans(edit.OldText, edit.NewText))
            {
                if (!inert && !Enumerable.Range(span.First, span.Last - span.First + 1).Any(executable.Contains))
                    return Whole($"the edit to {edit.RepoRelativePath} touches no executable code");
                var containing = inFile.Where(r => r.FirstLine <= span.First && span.Last <= r.LastLine).ToList();
                // An edit that sits in exactly one class selects that class; anything else selects every class in the file.
                foreach (var r in containing.Count == 1 ? containing : inFile) selected.Add(r.Class);
            }
        }

        var testClasses = new HashSet<string>(editedTestClasses.Concat(failingTestClasses), StringComparer.Ordinal);
        if (selected.Count > 0)
        {
            var hitting = pass.Classes.Where(c => c.ProductionClasses!.Overlaps(selected)).Select(c => c.TestClass).ToList();
            if (hitting.Count == 0) return Whole("no test class hit the edited class");
            testClasses.UnionWith(hitting);
        }
        return testClasses.Count == 0 ? Whole("nothing to select") : new TestSelection.Classes(testClasses);
    }

    /// <summary>True when the two texts differ only in comments, blank lines and lone braces.</summary>
    private static bool SameCode(string oldText, string newText) =>
        Code(oldText).SequenceEqual(Code(newText), StringComparer.Ordinal);

    private static IEnumerable<string> Code(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal) && l is not ("{" or "}"));

    private static TestSelection Whole(string reason) => new TestSelection.Whole(reason);
}
