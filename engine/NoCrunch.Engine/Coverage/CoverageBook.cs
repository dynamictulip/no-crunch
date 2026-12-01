namespace NoCrunch.Engine.Coverage;

/// <summary>
/// What one test class hit: per repo-relative source file, the lines it ran (files it did not touch are left out).
/// <paramref name="ProductionClasses"/> are the production classes (nested ones rolled up) with at least one line hit; null when not recorded.
/// </summary>
public sealed record ClassCoverage(string TestClass, IReadOnlyDictionary<string, IReadOnlySet<int>> Files, IReadOnlySet<string>? ProductionClasses = null);

/// <summary>A production class's extent in one file: its lowest and highest executable line.</summary>
public sealed record ClassRange(string Class, int FirstLine, int LastLine);

/// <summary>
/// One complete coverage pass over one test project.
/// </summary>
/// <param name="Executable">Repo-relative file to its executable lines, kept once for the pass (not per class).</param>
/// <param name="FailingHit">Repo-relative file to the lines hit by failing tests that were rerun alone.</param>
/// <param name="UnrefinedFailingClasses">Classes with a failing test whose alone-rerun did not give usable data.</param>
/// <param name="FileHashes">Repo-relative file to <see cref="ContentHash"/> of the file the pass was collected against.</param>
/// <param name="Assemblies">Repo-relative paths of the production projects that were instrumented.</param>
/// <param name="ClassRanges">Repo-relative file to the production classes in it, with their line ranges; null when the pass has no class data.</param>
/// <param name="PartialFiles">Files whose line hits come only from the test classes of a partial pass, so "not covered" cannot be told.</param>
public sealed record TestProjectPass(
    string TestProject,
    IReadOnlyList<ClassCoverage> Classes,
    IReadOnlyDictionary<string, IReadOnlySet<int>> Executable,
    IReadOnlyDictionary<string, IReadOnlySet<int>> FailingHit,
    IReadOnlySet<string> UnrefinedFailingClasses,
    IReadOnlyDictionary<string, string> FileHashes,
    IReadOnlySet<string> Assemblies,
    bool Stale = false,
    IReadOnlyDictionary<string, IReadOnlyList<ClassRange>>? ClassRanges = null,
    IReadOnlySet<string>? PartialFiles = null);

/// <summary>A file's line states (1-based, sorted). <see cref="Path"/> is repo-relative inside the book.</summary>
public sealed record FileMarkup(string Path, string Hash, bool Stale,
    IReadOnlyList<int> NotCovered, IReadOnlyList<int> Passing, IReadOnlyList<int> Failing);

/// <summary>
/// Merges the latest pass of every test project into per-file line states. A line is failing if a failing test hit it,
/// otherwise unmarked if a class with an unrefined failure hit it, otherwise passing if any test hit it, otherwise
/// not covered, but only when every test project that covers the file's production project has a pass for it.
/// No marker beats a wrong marker.
/// </summary>
public sealed class CoverageBook
{
    private readonly object _lock = new();
    private readonly Dictionary<string, TestProjectPass> _passes = new(StringComparer.Ordinal);

    public void Replace(TestProjectPass pass)
    {
        lock (_lock) _passes[pass.TestProject] = pass;
    }

    public TestProjectPass? PassFor(string testProject)
    {
        lock (_lock) return _passes.GetValueOrDefault(testProject);
    }

    /// <summary>
    /// Folds a pass over only some test classes into the project's existing pass: the rerun classes' entries are
    /// replaced (those that produced nothing are dropped), the files the partial pass covers take its executable lines,
    /// hashes and class ranges, and the result is no longer stale. Without an existing pass nothing happens.
    /// Where a file's text changed, the other classes' line hits on it are in old line numbers: they are dropped and
    /// the file becomes partial, so it shows hits but never "not covered".
    /// </summary>
    public void Merge(TestProjectPass partial, IReadOnlySet<string> rerunClasses)
    {
        lock (_lock)
        {
            if (!_passes.TryGetValue(partial.TestProject, out var existing)) return;
            var changed = partial.FileHashes
                .Where(f => !existing.FileHashes.TryGetValue(f.Key, out var old) || old != f.Value)
                .Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

            var ran = partial.Classes.Select(c => c.TestClass).ToHashSet(StringComparer.Ordinal);
            var classes = existing.Classes.Where(c => !rerunClasses.Contains(c.TestClass) && !ran.Contains(c.TestClass))
                .Select(c => c with { Files = c.Files.Where(f => !changed.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal) })
                .Concat(partial.Classes).ToList();

            var failingHit = existing.FailingHit.Where(f => !partial.Executable.ContainsKey(f.Key))
                .Concat(partial.FailingHit).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            var unrefined = existing.UnrefinedFailingClasses.Where(c => !rerunClasses.Contains(c))
                .Concat(partial.UnrefinedFailingClasses).ToHashSet(StringComparer.Ordinal);
            var partialFiles = (existing.PartialFiles ?? new HashSet<string>()).Concat(changed).ToHashSet(StringComparer.Ordinal);

            _passes[partial.TestProject] = existing with
            {
                Classes = classes,
                Executable = Overlay(existing.Executable, partial.Executable),
                FailingHit = failingHit,
                UnrefinedFailingClasses = unrefined,
                FileHashes = Overlay(existing.FileHashes, partial.FileHashes),
                Assemblies = existing.Assemblies.Concat(partial.Assemblies).ToHashSet(StringComparer.Ordinal),
                Stale = false,
                ClassRanges = partial.ClassRanges is null ? existing.ClassRanges : Overlay(existing.ClassRanges ?? new Dictionary<string, IReadOnlyList<ClassRange>>(), partial.ClassRanges),
                PartialFiles = partialFiles,
            };
        }
    }

    private static Dictionary<string, T> Overlay<T>(IReadOnlyDictionary<string, T> baseline, IReadOnlyDictionary<string, T> over)
    {
        var result = new Dictionary<string, T>(baseline, StringComparer.Ordinal);
        foreach (var (key, value) in over) result[key] = value;
        return result;
    }

    /// <summary>Marks the passes of the given test projects stale. True if any pass changed.</summary>
    public bool MarkStale(IReadOnlySet<string> staleTestProjects)
    {
        var changed = false;
        lock (_lock)
        {
            foreach (var key in _passes.Keys.Where(staleTestProjects.Contains).ToList())
            {
                if (_passes[key].Stale) continue;
                _passes[key] = _passes[key] with { Stale = true };
                changed = true;
            }
        }
        return changed;
    }

    public IReadOnlyList<TestProjectPass> All()
    {
        lock (_lock) return _passes.Values.OrderBy(p => p.TestProject, StringComparer.Ordinal).ToList();
    }

    /// <summary>Loads passes saved earlier. They are stale until a new pass replaces them.</summary>
    public void Restore(IEnumerable<TestProjectPass> passes)
    {
        lock (_lock)
            foreach (var p in passes) _passes[p.TestProject] = p with { Stale = true };
    }

    /// <param name="ownersOf">The production projects that own a repo-relative file.</param>
    /// <param name="testProjectsCovering">Every test project (MTP or not) whose references include a production project.</param>
    public IReadOnlyList<FileMarkup> Markup(Func<string, IReadOnlySet<string>> ownersOf,
        Func<string, IReadOnlySet<string>> testProjectsCovering)
    {
        List<TestProjectPass> passes;
        lock (_lock) passes = _passes.Values.ToList();
        var files = passes.SelectMany(p => p.Executable.Keys).Distinct(StringComparer.Ordinal)
            .OrderBy(f => f, StringComparer.Ordinal);
        var result = new List<FileMarkup>();
        foreach (var file in files)
            if (MarkupFor(file, passes, ownersOf, testProjectsCovering) is { } m) result.Add(m);
        return result;
    }

    private static FileMarkup? MarkupFor(string file, List<TestProjectPass> passes,
        Func<string, IReadOnlySet<string>> ownersOf, Func<string, IReadOnlySet<string>> testProjectsCovering)
    {
        var contributing = passes.Where(p => p.Executable.ContainsKey(file) && p.FileHashes.ContainsKey(file)).ToList();
        if (contributing.Count == 0) return null;

        // Test projects re-run one after another, so for a while they can disagree on the file's text. Show the freshest
        // reading (fresh passes over stale ones, then the larger group) instead of dropping the dots, and call it stale.
        var groups = contributing.GroupBy(p => p.FileHashes[file]).ToList();
        var disagree = groups.Count > 1;
        var best = groups.OrderByDescending(g => g.Count(p => !p.Stale)).ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal).First();
        var hash = best.Key;
        contributing = best.ToList();

        var executable = new HashSet<int>();
        var hit = new HashSet<int>();
        var unrefinedHit = new HashSet<int>();
        var failing = new HashSet<int>();
        foreach (var pass in contributing)
        {
            if (pass.FailingHit.TryGetValue(file, out var f)) failing.UnionWith(f);
            executable.UnionWith(pass.Executable[file]);
            foreach (var cls in pass.Classes.Where(c => c.Files.ContainsKey(file)))
            {
                var lines = cls.Files[file];
                hit.UnionWith(lines);
                if (pass.UnrefinedFailingClasses.Contains(cls.TestClass)) unrefinedHit.UnionWith(lines);
            }
        }

        var passing = hit.Where(l => !failing.Contains(l) && !unrefinedHit.Contains(l));
        var partialFile = contributing.Any(p => p.PartialFiles?.Contains(file) == true);
        var notCovered = !partialFile && NotCoveredAllowed(file, passes, ownersOf, testProjectsCovering)
            ? executable.Where(l => !hit.Contains(l) && !failing.Contains(l))
            : [];
        var markup = new FileMarkup(file, hash, disagree || contributing.Any(p => p.Stale),
            notCovered.Order().ToList(), passing.Order().ToList(), failing.Order().ToList());
        return markup.NotCovered.Count + markup.Passing.Count + markup.Failing.Count == 0 ? null : markup;
    }

    private static bool NotCoveredAllowed(string file, List<TestProjectPass> passes,
        Func<string, IReadOnlySet<string>> ownersOf, Func<string, IReadOnlySet<string>> testProjectsCovering)
    {
        var owners = ownersOf(file);
        if (owners.Count == 0) return false;
        return owners.All(owner => testProjectsCovering(owner).All(t =>
            passes.Any(p => p.TestProject == t && p.Assemblies.Contains(owner))));
    }
}
