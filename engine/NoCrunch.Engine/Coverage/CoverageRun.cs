using NoCrunch.Engine.Layout;
using NoCrunch.Engine.Testing;

namespace NoCrunch.Engine.Coverage;

/// <summary>One coverage pass over one test project. See <see cref="ICoverageRun"/>.</summary>
internal sealed class CoverageRun : ICoverageRun
{
    private readonly ICoverageSession _session;
    private readonly PathMap _map;
    private readonly string _testProject;
    private readonly IReadOnlyList<string> _instrumented;
    private readonly Func<string, string, Task> _log;
    private readonly string? _copyDir;
    private readonly List<ClassCoverage> _classes = [];
    /// <summary>Executable lines per repo-relative file, kept once however many classes report them.</summary>
    private readonly Dictionary<string, HashSet<int>> _executable = new(StringComparer.Ordinal);
    /// <summary>Per repo-relative file, each production class's lowest and highest executable line.</summary>
    private readonly Dictionary<string, Dictionary<string, (int First, int Last)>> _ranges = new(StringComparer.Ordinal);
    private readonly List<(string TestClass, TestResultUpdate Test)> _failing = [];
    private bool _failed;

    /// <param name="instrumented">Repo-relative paths of the production projects whose DLLs were instrumented.</param>
    /// <param name="copyDir">The copied output folder to delete on dispose, if any.</param>
    public CoverageRun(ICoverageSession session, PathMap map, string testProject, string targetPath,
        IReadOnlyList<string> instrumented, Func<string, string, Task> log, string? copyDir)
    {
        _session = session;
        _map = map;
        _testProject = testProject;
        TargetPath = targetPath;
        _instrumented = instrumented;
        _log = log;
        _copyDir = copyDir;
    }

    public string TargetPath { get; }

    public TestProjectPass? Pass { get; private set; }

    public async Task ClassFinishedAsync(string testClass, IReadOnlyList<TestResultUpdate> results, CancellationToken ct)
    {
        if (_failed) return;
        try
        {
            var classes = await SnapshotClassesAsync(ct);
            var hits = new Dictionary<string, IReadOnlySet<int>>(StringComparer.Ordinal);
            foreach (var (file, lines) in ByFile(classes))
            {
                if (!_executable.TryGetValue(file, out var executable)) _executable[file] = executable = [];
                executable.UnionWith(lines.Executable);
                if (lines.Hit.Count > 0) hits[file] = lines.Hit;
            }
            foreach (var c in classes.Where(c => c.Executable.Count > 0))
            {
                if (!_ranges.TryGetValue(c.File, out var inFile)) _ranges[c.File] = inFile = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
                var (first, last) = (c.Executable.Min(), c.Executable.Max());
                inFile[c.Class] = inFile.TryGetValue(c.Class, out var seen) ? (Math.Min(seen.First, first), Math.Max(seen.Last, last)) : (first, last);
            }
            var produced = classes.Where(c => c.Hit.Count > 0).Select(c => c.Class).ToHashSet(StringComparer.Ordinal);
            _classes.Add(new ClassCoverage(testClass, hits, produced));
            // Rows of a theory share its UID, and rerunning the UID runs every row: once is enough.
            foreach (var r in results.Where(r => r.State == TestState.Failed && !_failing.Any(f => f.Test.Id.Uid == r.Id.Uid))) _failing.Add((testClass, r));
        }
        catch (Exception ex)
        {
            await Fail($"Coverage snapshot after {testClass} failed: {ex.Message}", ex);
        }
    }

    public async Task FinishedAsync(RunAlone runAlone, CancellationToken ct)
    {
        if (_failed) return;
        var failingHit = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var unrefined = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var (testClass, test) in _failing)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var state = await runAlone(test, ct);
                    var files = await SnapshotAsync(ct);
                    if (state != TestState.Failed)
                    {
                        await _log("warning", $"{test.Id.Key} failed, then passed when rerun alone (flaky?); its lines are not marked as hit by a failing test.");
                        continue;
                    }
                    foreach (var (file, lines) in files)
                    {
                        if (!failingHit.TryGetValue(file, out var set)) failingHit[file] = set = [];
                        set.UnionWith(lines.Hit);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    unrefined.Add(testClass);
                    await _log("warning", $"Could not collect coverage for failing test {test.Id.Key}: {ex.Message}");
                    try { await _session.SnapshotCoberturaAsync(ct); } catch (Exception) { /* discard what the broken rerun left behind */ }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the caller, or the runner's inactivity watchdog stopped a hung rerun: either way there is no
            // pass, and the runner must see the cancellation to stop the test host and report the timeout.
            _failed = true;
            throw;
        }

        Pass = new TestProjectPass(
            _testProject, _classes.ToList(),
            _executable.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<int>)kv.Value, StringComparer.Ordinal),
            failingHit.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<int>)kv.Value, StringComparer.Ordinal),
            unrefined, HashesOf(_executable.Keys),
            _instrumented.ToHashSet(StringComparer.Ordinal),
            ClassRanges: _ranges.ToDictionary(f => f.Key,
                f => (IReadOnlyList<ClassRange>)f.Value.Select(c => new ClassRange(c.Key, c.Value.First, c.Value.Last))
                    .OrderBy(r => r.FirstLine).ThenBy(r => r.Class, StringComparer.Ordinal).ToList(), StringComparer.Ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        await _session.DisposeAsync();
        if (_copyDir is not null)
        {
            try { if (Directory.Exists(_copyDir)) Directory.Delete(_copyDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task Fail(string message, Exception ex)
    {
        _failed = true;
        Pass = null;
        await _log("warning", ex is OperationCanceledException ? message + " (cancelled or timed out)" : message);
    }

    private async Task<Dictionary<string, LineSet>> SnapshotAsync(CancellationToken ct) => ByFile(await SnapshotClassesAsync(ct));

    /// <summary>The snapshot's classes with repo-relative files; classes outside the repo's sources are left out.</summary>
    private async Task<List<ClassLines>> SnapshotClassesAsync(CancellationToken ct)
    {
        var classes = new List<ClassLines>();
        foreach (var c in CoberturaParser.ParseClasses(await _session.SnapshotCoberturaAsync(ct)))
            if (ToRepoRelative(c.File) is { } rel) classes.Add(c with { File = rel });
        return classes;
    }

    private static Dictionary<string, LineSet> ByFile(IEnumerable<ClassLines> classes) =>
        classes.GroupBy(c => c.File, StringComparer.Ordinal).ToDictionary(g => g.Key,
            g => new LineSet(g.SelectMany(c => c.Executable).ToHashSet(), g.SelectMany(c => c.Hit).ToHashSet()), StringComparer.Ordinal);

    /// <summary>The repo-relative path of a file named by the report (a mirror path), or null if it is not a repo source file.</summary>
    private string? ToRepoRelative(string path)
    {
        string repo;
        try { repo = _map.ToRepo(path); }
        catch (ArgumentException) { return null; }
        var rel = _map.RepoRelative(repo);
        return rel.StartsWith("obj/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal)
               || rel.StartsWith(".nocrunch/", StringComparison.Ordinal) ? null : rel;
    }

    private Dictionary<string, string> HashesOf(IEnumerable<string> files)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rel in files.Distinct(StringComparer.Ordinal))
        {
            try { hashes[rel] = ContentHash.OfFile(_map.MirrorPath(rel)); }
            catch (IOException) { }
        }
        return hashes;
    }
}
