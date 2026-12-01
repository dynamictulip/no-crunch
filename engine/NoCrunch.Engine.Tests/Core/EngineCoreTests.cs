using System.Collections.Concurrent;
using NoCrunch.Engine.Build;
using NoCrunch.Engine.Core;
using NoCrunch.Engine.Coverage;
using NoCrunch.Engine.Graph;
using NoCrunch.Engine.Layout;
using NoCrunch.Engine.Testing;
using NoCrunch.Engine.Tests.Graph;
using NoCrunch.Engine.Tests.Layout;
using NoCrunch.Engine.Workspace;

namespace NoCrunch.Engine.Tests.Core;

[TestClass]
public class EngineCoreTests
{
    private const string Core = "src/Core/Core.csproj";
    private const string CoreTests = "tests/Core.Tests/Core.Tests.csproj";
    private const string Other = "tests/Other.Tests/Other.Tests.csproj";
    private const string Legacy = "tests/Legacy.Tests/Legacy.Tests.csproj";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private sealed class FakeWorkspace : IWorkspaceStrategy
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public Func<IReadOnlyCollection<string>, IReadOnlyCollection<string>> OnSync { get; set; } = paths => paths.ToList();
        public IReadOnlyCollection<string> ReconcileResult { get; set; } = [];
        /// <summary>The text the mirror had before a sync of this C# file; recorded like the real mirror does, first one wins.</summary>
        public Func<string, string?> PreviousOf { get; set; } = _ => null;
        /// <summary>Runs after changes are applied (and reported to the progress sink) but before Sync returns.</summary>
        public Func<CancellationToken, Task> SyncGate { get; set; } = _ => Task.CompletedTask;
        private readonly HashSet<string> _alreadyInMirror = [];

        /// <summary>Makes the next sync of any path report it again, as if its content had changed since.</summary>
        public void ForgetMirror() { lock (_alreadyInMirror) _alreadyInMirror.Clear(); }

        public Func<string, bool> TracksPath { get; set; } = _ => true;
        public bool Tracks(string repoPath) => TracksPath(repoPath);

        public Task InitializeAsync(CancellationToken ct) { Calls.Enqueue("init"); return Task.CompletedTask; }

        public async Task<IReadOnlyCollection<string>> SyncAsync(IReadOnlyCollection<string> paths, CancellationToken ct, ISet<string>? progress = null,
            IDictionary<string, string?>? previousText = null)
        {
            Calls.Enqueue("sync:" + string.Join(",", paths.Order()));
            // Like the real mirror: a file already copied with the same content is not reported again.
            var changed = OnSync(paths).Where(p => { lock (_alreadyInMirror) return _alreadyInMirror.Add(p); }).ToList();
            foreach (var c in changed) progress?.Add(c);
            foreach (var c in changed.Where(c => c.EndsWith(".cs", StringComparison.Ordinal)))
                if (previousText is not null && !previousText.ContainsKey(c)) previousText[c] = PreviousOf(c);
            await SyncGate(ct);
            return changed;
        }

        public Task<IReadOnlyCollection<string>> ReconcileAsync(CancellationToken ct, ISet<string>? progress = null)
        {
            Calls.Enqueue("reconcile");
            foreach (var c in ReconcileResult) progress?.Add(c);
            return Task.FromResult(ReconcileResult);
        }

        public string MirrorPathOf(string repoRelativePath) => "/m/" + repoRelativePath;
    }

    private sealed class FakeBuild : IBuildStep
    {
        public ConcurrentQueue<string[]> Builds { get; } = new();
        public int Restores;
        public int RestoreFailuresRemaining;
        public Func<CancellationToken, Task> Gate { get; set; } = _ => Task.CompletedTask;
        public HashSet<string> Failing { get; } = [];

        public Task RestoreAsync(string mirrorSolutionPath, CancellationToken ct)
        {
            Interlocked.Increment(ref Restores);
            if (Interlocked.Decrement(ref RestoreFailuresRemaining) >= 0) throw new InvalidOperationException("Restore failed: feed unreachable");
            return Task.CompletedTask;
        }

        public async Task<IReadOnlyDictionary<string, BuildOutcome>> BuildAsync(IReadOnlyList<ProjectInfo> inOrder,
            Func<ProjectInfo, Task>? onStarted, Func<BuildOutcome, Task>? onFinished, CancellationToken ct)
        {
            Builds.Enqueue(inOrder.Select(p => p.RepoRelativePath).ToArray());
            var result = new Dictionary<string, BuildOutcome>();
            try { await Gate(ct); }
            catch (OperationCanceledException)
            {
                foreach (var p in inOrder) result[p.RepoRelativePath] = new BuildOutcome(p.RepoRelativePath, BuildStatus.Cancelled, "", null);
                return result;
            }
            foreach (var p in inOrder)
            {
                var o = new BuildOutcome(p.RepoRelativePath, Failing.Contains(p.RepoRelativePath) ? BuildStatus.Failed : BuildStatus.Succeeded, "", null);
                result[p.RepoRelativePath] = o;
                if (onFinished is not null) await onFinished(o);
            }
            return result;
        }
    }

    private sealed class FakeTests : ITestStep
    {
        public ConcurrentQueue<string> Runs { get; } = new();
        public Dictionary<string, (string method, TestState state)[]> Tests { get; } = new()
        {
            [CoreTests] = [("A", TestState.Passed), ("B", TestState.Passed)],
            [Other] = [("O", TestState.Passed)],
        };
        public ConcurrentBag<string> Executed { get; } = [];
        /// <summary>Test class per method name; "T" when absent.</summary>
        public Dictionary<string, string> Classes { get; } = new();
        /// <summary>Repo path of the file declaring a method's test, as the runner reports it.</summary>
        public Dictionary<string, string> FilePaths { get; } = new();
        public string? FailureMessage { get; set; }
        /// <summary>
        /// Theories whose data can't be listed up front (xUnit with non-serialisable data): discovery reports the method once,
        /// the run reports one result per row with the method's UID and the row as the variant.
        /// </summary>
        public Dictionary<string, (string variant, TestState state)[]> Rows { get; } = new();
        /// <summary>Runs after discovery, before the tests execute; cancelling it cancels the run, like the real runner.</summary>
        public Func<string, CancellationToken, Task> RunGate { get; set; } = (_, _) => Task.CompletedTask;
        /// <summary>When set, the test host "crashes" while running the test with this method name.</summary>
        public string? CrashWhileRunning { get; set; }

        public async Task<ProjectRunOutcome> RunAsync(ProjectInfo project, Func<TestId, bool> shouldRun,
            Func<IReadOnlyList<TestResultUpdate>, Task> onUpdates, CancellationToken ct, NoCrunch.Engine.Coverage.ICoverageRun? coverage = null)
        {
            Runs.Enqueue(project.RepoRelativePath);
            var ids = Tests[project.RepoRelativePath].Select(t => (id: new TestId(project.RepoRelativePath, Classes.GetValueOrDefault(t.method, "T"), t.method, t.method), t.state)).ToList();
            TestResultUpdate WithPath(TestResultUpdate u) => FilePaths.TryGetValue(u.Id.Method!, out var f) ? u with { FilePath = f } : u;
            await onUpdates(ids.Select(t => WithPath(U(t.id, shouldRun(t.id) ? TestState.Queued : TestState.Excluded))).ToList());
            try { await RunGate(project.RepoRelativePath, ct); }
            catch (OperationCanceledException) { return new ProjectRunOutcome(project.RepoRelativePath, ProjectRunStatus.Cancelled, null); }
            if (CrashWhileRunning is { } crashing && ids.FirstOrDefault(t => t.id.Method == crashing) is { id: not null } victim)
            {
                // The host dies part-way: one test has started, the rest are still queued.
                await onUpdates([U(victim.id, TestState.Running)]);
                return new ProjectRunOutcome(project.RepoRelativePath, ProjectRunStatus.Crashed, "Test host exited with code 134");
            }
            var ran = ids.Where(t => shouldRun(t.id)).ToList();
            foreach (var t in ran) Executed.Add(t.id.Key);
            if (ran.Count > 0)
                await onUpdates(ran.SelectMany(t => Rows.TryGetValue(t.id.Method!, out var rows)
                    ? rows.Select(r => U(t.id with { Variant = r.variant }, r.state) with { DurationMs = 10 })
                    : [WithPath(U(t.id, t.state) with { Message = t.state == TestState.Failed ? FailureMessage : null })]).ToList());
            return new ProjectRunOutcome(project.RepoRelativePath, ProjectRunStatus.Completed, null);
        }
    }

    private sealed class Recorder : IEngineEvents
    {
        public ConcurrentQueue<string> Log { get; } = new();
        public ConcurrentQueue<TestResultUpdate> Results { get; } = new();
        public ConcurrentQueue<ProjectRunOutcome> RunsFinished { get; } = new();
        public ConcurrentQueue<(string project, int count)> Discoveries { get; } = new();
        public ConcurrentQueue<IReadOnlyList<FileMarkup>> CoverageUpdates { get; } = new();
        public ConcurrentQueue<CoverageAvailability> CoverageStatuses { get; } = new();
        public Task CoverageUpdated(IReadOnlyList<FileMarkup> files) { CoverageUpdates.Enqueue(files); return Task.CompletedTask; }
        public Task CoverageStatus(CoverageAvailability availability) { CoverageStatuses.Enqueue(availability); return Task.CompletedTask; }
        private int _idle;
        public SemaphoreSlim IdleSignal { get; } = new(0);

        public ConcurrentQueue<(EngineState state, int queued)> StatesQueue { get; } = new();
        public List<(EngineState state, int queued)> States => StatesQueue.ToList();

        public Task StateChanged(EngineState state, int queuedProjects)
        {
            StatesQueue.Enqueue((state, queuedProjects));
            Log.Enqueue("state:" + state);
            if (state == EngineState.Idle) { Interlocked.Increment(ref _idle); IdleSignal.Release(); }
            return Task.CompletedTask;
        }
        public Task ProjectBuildStarted(string project) => Task.CompletedTask;
        public Task ProjectBuildFinished(BuildOutcome outcome) { Log.Enqueue("built:" + outcome.Project + ":" + outcome.Status); return Task.CompletedTask; }
        public Task TestsDiscovered(string project, IReadOnlyList<TestResultUpdate> tests)
        {
            Discoveries.Enqueue((project, tests.Count));
            foreach (var t in tests) Results.Enqueue(t);
            return Task.CompletedTask;
        }
        public Task TestResults(IReadOnlyList<TestResultUpdate> updates) { foreach (var u in updates) Results.Enqueue(u); return Task.CompletedTask; }
        public Task ProjectRunFinished(ProjectRunOutcome outcome) { RunsFinished.Enqueue(outcome); return Task.CompletedTask; }
        public Task Log_(string level, string message) => Task.CompletedTask;
        Task IEngineEvents.Log(string level, string message) { Log.Enqueue(level + ":" + message); return Task.CompletedTask; }

        public async Task WaitIdleAsync()
        {
            if (!await IdleSignal.WaitAsync(Wait)) Assert.Fail("Engine did not become idle. Log: " + string.Join(" | ", Log));
        }
    }

    private static TestResultUpdate U(TestId id, TestState s) => new(id, id.Method ?? id.Uid, s, null, null, null, null, null);

    private sealed record Harness(EngineCore Core, FakeWorkspace Ws, FakeBuild Build, FakeTests Tests, Recorder Events, string Root, ResultStore Store, GraphGate Graph, PathMap Map);

    private sealed class GraphGate
    {
        public Func<CancellationToken, Task> Gate { get; set; } = _ => Task.CompletedTask;
    }

    private static async Task<Harness> CreateAsync(Action<FakeBuild>? configureBuild = null, ResultStore? store = null, bool start = true,
        ICoverageRunFactory? coverage = null, CoverageStore? coverageStore = null, ProjectInfo[]? extraProjects = null,
        Action<FakeTests, PathMap>? configureTests = null)
    {
        var root = TempDir.Create();
        File.WriteAllText(Path.Combine(root, "S.slnx"), "");
        var layout = RepoLayout.Resolve(Path.Combine(root, "S.slnx"));
        var query = new ProjectGraphTests.FakeQuery(
            [.. new[]
            {
                ProjectGraphTests.P(Core, items: ["src/Core/Calc.cs"]),
                ProjectGraphTests.P(CoreTests, test: true, refs: [Core], items: ["tests/Core.Tests/CalcTests.cs"]),
                ProjectGraphTests.P(Other, test: true, items: ["tests/Other.Tests/OtherTests.cs"]),
                ProjectGraphTests.P(Legacy, test: true) with { IsMtp = false },
            }, .. extraProjects ?? []]);

        var ws = new FakeWorkspace { OnSync = paths => paths.Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).ToList() };
        var build = new FakeBuild();
        configureBuild?.Invoke(build);
        var tests = new FakeTests();
        var map = new PathMap(layout.RepoRoot, layout.MirrorRoot);
        configureTests?.Invoke(tests, map);
        var events = new Recorder();
        store ??= new ResultStore(Path.Combine(layout.StateDir, "results.json"));
        var gate = new GraphGate();
        var core = new EngineCore(ws, async ct => { await gate.Gate(ct); return await ProjectGraph.LoadAsync(layout, query, ct); }, build, tests, store, events,
            map, layout.SolutionPath, coverage, coverageStore)
        {
            Debounce = TimeSpan.FromMilliseconds(80),
            MaxParallelTestProjects = 2,
            RetryDelay = TimeSpan.FromMilliseconds(200),
        };
        var h = new Harness(core, ws, build, tests, events, root, store, gate, map);
        if (start)
        {
            await core.StartAsync(CancellationToken.None);
            await events.WaitIdleAsync();
        }
        return h;
    }

    private static void Drain(Harness h)
    {
        while (h.Build.Builds.TryDequeue(out _)) { }
        while (h.Tests.Runs.TryDequeue(out _)) { }
        while (h.Ws.Calls.TryDequeue(out _)) { }
        while (h.Events.Results.TryDequeue(out _)) { }
        h.Tests.Executed.Clear();
    }

    private string Abs(Harness h, string rel) => Path.Combine(h.Root, rel);

    [TestMethod]
    public async Task Startup_emits_stale_then_runs_all_tests()
    {
        var root = TempDir.Create();
        var store = new ResultStore(Path.Combine(root, "results.json"));
        var old = U(new TestId(Other, "T", "O", "O"), TestState.Passed);
        store.Save([old]);

        var h = await CreateAsync(store: store);

        var first = h.Events.Results.First(r => r.Id.Key == old.Id.Key);
        Assert.AreEqual(TestState.Stale, first.State, "stored results are shown stale first");
        Assert.AreEqual(TestState.Passed, first.LastOutcome, "the previous outcome is kept while stale");
        CollectionAssert.Contains(h.Tests.Runs.ToArray(), CoreTests, "test project without stored results runs");
        CollectionAssert.Contains(h.Tests.Runs.ToArray(), Other, "every test project runs once startup has finished");
        Assert.AreEqual(TestState.Passed, h.Events.Results.Last(r => r.Id.Key == old.Id.Key).State, "stale result is replaced");
        Assert.AreEqual(1, h.Build.Restores);
        Assert.IsTrue(h.Ws.Calls.Contains("reconcile"));
    }

    [TestMethod]
    public async Task Graph_is_loaded_after_restore_so_package_provided_test_settings_are_seen()
    {
        var h = await CreateAsync(start: false);
        var restoresWhenGraphLoaded = new List<int>();
        h.Graph.Gate = _ => { restoresWhenGraphLoaded.Add(h.Build.Restores); return Task.CompletedTask; };

        await h.Core.StartAsync(CancellationToken.None);
        await h.Events.WaitIdleAsync();

        Assert.AreEqual(1, h.Build.Restores);
        CollectionAssert.AreEqual(new[] { 1 }, restoresWhenGraphLoaded, "restore runs before the graph is read");
    }

    [TestMethod]
    public async Task Debounces_bursts_into_one_cycle()
    {
        var h = await CreateAsync();
        Drain(h);

        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs")]);
        await Task.Delay(20);
        h.Core.FilesChanged([Abs(h, "tests/Core.Tests/CalcTests.cs")]);
        await h.Events.WaitIdleAsync();

        Assert.AreEqual(1, h.Build.Builds.Count);
        CollectionAssert.AreEqual(new[] { Core, CoreTests }, h.Build.Builds.Single());
    }

    [TestMethod]
    public async Task Change_to_a_project_in_the_running_cycle_cancels_and_unions()
    {
        var h = await CreateAsync();
        Drain(h);
        var firstBuildStarted = new TaskCompletionSource();
        var cancelledFirst = new TaskCompletionSource();
        var calls = 0;
        h.Build.Gate = async ct =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            firstBuildStarted.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { cancelledFirst.SetResult(); throw; }
        };

        h.Core.FilesChanged([Abs(h, "tests/Core.Tests/CalcTests.cs"), Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await firstBuildStarted.Task.WaitAsync(Wait);
        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs")]);
        await cancelledFirst.Task.WaitAsync(Wait);
        await h.Events.WaitIdleAsync();

        var builds = h.Build.Builds.ToArray();
        Assert.AreEqual(2, builds.Length);
        CollectionAssert.AreEquivalent(new[] { Core, CoreTests, Other }, builds[1]);
        Assert.AreEqual(1, h.Tests.Runs.Count(r => r == Other), "Other runs once, in the second cycle");
    }

    /// <summary>Holds the first build open until released; reports whether the engine cancelled it.</summary>
    private sealed class HeldBuild
    {
        public TaskCompletionSource Started { get; } = new();
        public TaskCompletionSource Release { get; } = new();
        public bool Interrupted { get; private set; }
        private int _calls;

        public HeldBuild(FakeBuild build) => build.Gate = async ct =>
        {
            if (Interlocked.Increment(ref _calls) != 1) return;
            Started.SetResult();
            try { await Release.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { Interrupted = true; throw; }
        };
    }

    [TestMethod]
    public async Task Change_to_a_project_outside_the_running_cycle_waits_for_it_to_finish()
    {
        var h = await CreateAsync();
        Drain(h);
        var held = new HeldBuild(h.Build);

        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await held.Started.Task.WaitAsync(Wait);
        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs")]);
        await Task.Delay(300); // well past the 80 ms debounce: an interrupt would have happened by now
        held.Release.SetResult();
        await h.Events.WaitIdleAsync();
        await h.Events.WaitIdleAsync();

        Assert.IsFalse(held.Interrupted, "Core and Core.Tests aren't part of the running cycle");
        var builds = h.Build.Builds.ToArray();
        Assert.AreEqual(2, builds.Length, "the change is picked up by the next cycle");
        CollectionAssert.AreEqual(new[] { Other }, builds[0]);
        CollectionAssert.AreEqual(new[] { Core, CoreTests }, builds[1]);
    }

    [TestMethod]
    public async Task Change_to_a_file_in_no_project_does_not_interrupt()
    {
        var h = await CreateAsync();
        Drain(h);
        var held = new HeldBuild(h.Build);

        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await held.Started.Task.WaitAsync(Wait);
        h.Core.FilesChanged([Abs(h, "build.log")]);
        await Task.Delay(300);
        held.Release.SetResult();
        await h.Events.WaitIdleAsync();

        Assert.IsFalse(held.Interrupted);
    }

    [TestMethod]
    public async Task Project_file_change_interrupts_even_outside_the_running_cycle()
    {
        var h = await CreateAsync();
        Drain(h);
        var held = new HeldBuild(h.Build);

        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await held.Started.Task.WaitAsync(Wait);
        // A project file can change references, so which projects the running cycle needs is no longer known.
        h.Core.FilesChanged([Abs(h, "src/Core/Core.csproj")]);
        await Task.Delay(300);
        held.Release.TrySetResult();
        await h.Events.WaitIdleAsync();

        Assert.IsTrue(held.Interrupted);
    }

    [TestMethod]
    public async Task Running_a_test_outside_the_running_cycle_waits_for_it_to_finish()
    {
        var h = await CreateAsync();
        Drain(h);
        var held = new HeldBuild(h.Build);

        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await held.Started.Task.WaitAsync(Wait);
        h.Core.RunTests([$"{CoreTests}|T|A"]);
        await Task.Delay(300);
        held.Release.SetResult();
        await h.Events.WaitIdleAsync();
        await h.Events.WaitIdleAsync();

        Assert.IsFalse(held.Interrupted);
        Assert.AreEqual(1, h.Tests.Runs.Count(r => r == CoreTests), "the requested test runs in the next cycle");
    }

    [TestMethod]
    public async Task Burst_over_200_files_triggers_reconcile_not_sync()
    {
        var h = await CreateAsync();
        Drain(h);
        h.Ws.ReconcileResult = ["src/Core/Calc.cs"];

        h.Core.FilesChanged(Enumerable.Range(0, 201).Select(i => Abs(h, $"src/Core/F{i}.cs")).ToList());
        await h.Events.WaitIdleAsync();

        CollectionAssert.Contains(h.Ws.Calls.ToArray(), "reconcile");
        Assert.IsFalse(h.Ws.Calls.Any(c => c.StartsWith("sync:")));
        CollectionAssert.AreEqual(new[] { Core, CoreTests }, h.Build.Builds.Single());
    }

    [TestMethod]
    public async Task Graph_file_change_reloads_graph_and_restores()
    {
        var h = await CreateAsync();
        Drain(h);
        var restoresBefore = h.Build.Restores;

        h.Core.FilesChanged([Abs(h, "src/Core/Core.csproj")]);
        await h.Events.WaitIdleAsync();

        Assert.AreEqual(restoresBefore + 1, h.Build.Restores);
        CollectionAssert.AreEqual(new[] { Core, CoreTests }, h.Build.Builds.Single());
    }

    [TestMethod]
    public async Task Previously_failing_projects_run_first()
    {
        var h = await CreateAsync();
        h.Tests.Tests[Other] = [("O", TestState.Failed)];
        h.Core.RunAll();
        await h.Events.WaitIdleAsync();
        h.Core.MaxParallelTestProjects = 1;
        Drain(h);

        h.Core.RunAll();
        await h.Events.WaitIdleAsync();

        Assert.AreEqual(Other, h.Tests.Runs.First());
    }

    [TestMethod]
    public async Task Excluded_tests_not_run_but_RunTests_runs_them()
    {
        var h = await CreateAsync();
        h.Core.SetExclusions(new ExclusionSet([new ExclusionRule(CoreTests, "T", "A", null)]));
        Drain(h);

        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs")]);
        await h.Events.WaitIdleAsync();
        CollectionAssert.AreEquivalent(new[] { $"{CoreTests}|T|B" }, h.Tests.Executed.ToArray());
        Assert.AreEqual(TestState.Excluded, h.Events.Results.Last(r => r.Id.Method == "A").State);

        Drain(h);
        while (h.Events.Discoveries.TryDequeue(out _)) { }
        h.Core.RunTests([$"{CoreTests}|T|A"]);
        await h.Events.WaitIdleAsync();
        CollectionAssert.AreEquivalent(new[] { $"{CoreTests}|T|A" }, h.Tests.Executed.ToArray());
        Assert.AreEqual(0, h.Events.Discoveries.Count, "a manual-only run must not replace the project's test list");
    }

    [TestMethod]
    public async Task A_wholly_excluded_test_project_is_not_built()
    {
        var h = await CreateAsync();
        h.Core.SetExclusions(new ExclusionSet([new ExclusionRule(Other, null, null, null)]));
        Drain(h);

        h.Core.RunAll();
        await h.Events.WaitIdleAsync();
        Assert.IsFalse(h.Build.Builds.SelectMany(b => b).Contains(Other), "excluded project built");
        Assert.IsFalse(h.Tests.Runs.Contains(Other), "excluded project run");
        Assert.IsTrue(h.Tests.Runs.Contains(CoreTests));
    }

    [TestMethod]
    public async Task A_wholly_excluded_test_project_is_built_for_a_manual_run_or_when_included_again()
    {
        var h = await CreateAsync();
        h.Core.SetExclusions(new ExclusionSet([new ExclusionRule(Other, null, null, null)]));
        Drain(h);

        h.Core.RunTests([$"{Other}|T|O"]);
        await h.Events.WaitIdleAsync();
        Assert.IsTrue(h.Build.Builds.SelectMany(b => b).Contains(Other), "manual run builds it");
        CollectionAssert.AreEquivalent(new[] { $"{Other}|T|O" }, h.Tests.Executed.ToArray());

        Drain(h);
        h.Core.SetExclusions(ExclusionSet.Empty);
        await h.Events.WaitIdleAsync();
        Assert.IsTrue(h.Build.Builds.SelectMany(b => b).Contains(Other), "including it again builds it");
        Assert.IsTrue(h.Tests.Runs.Contains(Other));
    }

    [TestMethod]
    public void A_project_with_a_test_included_again_is_not_wholly_excluded()
    {
        var set = new ExclusionSet([new ExclusionRule(Other, null, null, null), new ExclusionRule(Other, "T", "O", null, Include: true)]);
        Assert.IsFalse(set.ExcludesWholeProject(Other));
        Assert.IsTrue(new ExclusionSet([new ExclusionRule(Other, null, null, null)]).ExcludesWholeProject(Other));
        Assert.IsFalse(new ExclusionSet([new ExclusionRule(Other, "T", null, null)]).ExcludesWholeProject(Other));
    }

    [TestMethod]
    public async Task Paused_queues_changes_and_Resume_runs_them()
    {
        var h = await CreateAsync();
        Drain(h);

        h.Core.Pause();
        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs")]);
        await Task.Delay(300);
        Assert.AreEqual(0, h.Build.Builds.Count);
        CollectionAssert.Contains(h.Events.Log.ToArray(), "state:Paused");

        h.Core.Resume();
        await h.Events.WaitIdleAsync();
        CollectionAssert.AreEqual(new[] { Core, CoreTests }, h.Build.Builds.Single());
    }

    [TestMethod]
    public async Task Non_mtp_test_project_reported_unsupported()
    {
        var h = await CreateAsync();
        var legacy = h.Events.RunsFinished.Single(r => r.Project == Legacy);
        Assert.AreEqual(ProjectRunStatus.UnsupportedNotMtp, legacy.Status);
        Assert.IsFalse(h.Tests.Runs.Contains(Legacy));
    }

    [TestMethod]
    public async Task Failed_build_reruns_with_next_cycle_and_skips_tests()
    {
        var h = await CreateAsync(b => b.Failing.Add(Core));
        Assert.IsFalse(h.Tests.Runs.Contains(CoreTests), "tests of a failed dependency are not run");
        h.Build.Failing.Clear();
        Drain(h);

        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await h.Events.WaitIdleAsync();

        CollectionAssert.Contains(h.Build.Builds.Single(), Core, "previously failed project is rebuilt");
    }

    [TestMethod]
    public async Task Cancel_during_graph_load_keeps_synced_changes()
    {
        var h = await CreateAsync();
        Drain(h);
        var graphStarted = new TaskCompletionSource();
        var calls = 0;
        h.Graph.Gate = async ct =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            graphStarted.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        h.Core.FilesChanged([Abs(h, "src/Core/Core.csproj")]);
        await graphStarted.Task.WaitAsync(Wait);
        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await h.Events.WaitIdleAsync();

        CollectionAssert.AreEquivalent(new[] { Core, CoreTests, Other }, h.Build.Builds.Single());
    }

    [TestMethod]
    public async Task Cancel_during_sync_keeps_files_already_copied()
    {
        var h = await CreateAsync();
        Drain(h);
        var syncStarted = new TaskCompletionSource();
        var calls = 0;
        h.Ws.SyncGate = async ct =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            syncStarted.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs")]);
        await syncStarted.Task.WaitAsync(Wait);
        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await h.Events.WaitIdleAsync();

        CollectionAssert.AreEquivalent(new[] { Core, CoreTests, Other }, h.Build.Builds.Single());
    }

    [TestMethod]
    public async Task Failed_restore_keeps_changes_and_is_retried()
    {
        var h = await CreateAsync();
        Drain(h);
        h.Build.RestoreFailuresRemaining = 1;

        h.Core.FilesChanged([Abs(h, "src/Core/Core.csproj")]);
        var deadline = DateTime.UtcNow + Wait;
        while (h.Build.Builds.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(50);

        Assert.IsTrue(h.Build.Restores >= 3, $"restore retried (startup + failed + retry), was {h.Build.Restores}");
        CollectionAssert.AreEquivalent(new[] { Core, CoreTests }, h.Build.Builds.Single());
    }

    private const string TheoryKey = $"{CoreTests}|T|Th";
    private static string RowKey(string row) => $"{TheoryKey}|{row}";

    private static async Task<Harness> CreateWithTheoryAsync(params (string variant, TestState state)[] rows)
    {
        var h = await CreateAsync(start: false);
        h.Tests.Tests[CoreTests] = [("A", TestState.Passed), ("Th", TestState.Passed)];
        h.Tests.Rows["Th"] = rows;
        await h.Core.StartAsync(CancellationToken.None);
        await h.Events.WaitIdleAsync();
        return h;
    }

    [TestMethod]
    public async Task Theory_whose_rows_are_only_known_at_run_time_takes_the_worst_row_result()
    {
        var h = await CreateWithTheoryAsync(("Th(1)", TestState.Passed), ("Th(2)", TestState.Failed));

        var stored = h.Store.Load();
        Assert.AreEqual(TestState.Failed, stored[TheoryKey].State, "the theory must not stay queued");
        Assert.AreEqual(20.0, stored[TheoryKey].DurationMs, "run time is the rows' total");
        Assert.AreEqual(TestState.Passed, stored[RowKey("Th(1)")].State);
        Assert.AreEqual(TestState.Failed, stored[RowKey("Th(2)")].State);
        Assert.AreEqual(TheoryKey, stored[RowKey("Th(1)")].TheoryKey, "rows say which theory they belong to");
    }

    [TestMethod]
    public async Task Theory_rows_stay_visible_while_queued_and_vanish_when_no_longer_reported()
    {
        var h = await CreateWithTheoryAsync(("Th(1)", TestState.Passed), ("Th(2)", TestState.Failed));
        Drain(h);
        h.Tests.Rows["Th"] = [("Th(1)", TestState.Passed)];

        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs")]);
        await h.Events.WaitIdleAsync();

        var queuedRow = h.Events.Results.FirstOrDefault(r => r.Id.Key == RowKey("Th(2)") && r.State == TestState.Queued);
        Assert.IsNotNull(queuedRow, "earlier rows are queued with the theory, not dropped");
        Assert.AreEqual(TestState.Failed, queuedRow.LastOutcome);
        var stored = h.Store.Load();
        Assert.IsFalse(stored.ContainsKey(RowKey("Th(2)")), "a row the theory no longer produces is removed");
        Assert.AreEqual(TestState.Passed, stored[TheoryKey].State);
    }

    [TestMethod]
    public async Task Running_one_theory_row_by_hand_runs_the_theory_and_marks_its_rows_manual()
    {
        var h = await CreateWithTheoryAsync(("Th(1)", TestState.Passed), ("Th(2)", TestState.Passed));
        h.Core.SetExclusions(new ExclusionSet([new ExclusionRule(CoreTests, "T", "Th", null)]));
        Drain(h);

        h.Core.RunTests([RowKey("Th(2)")]);
        await h.Events.WaitIdleAsync();

        CollectionAssert.Contains(h.Tests.Executed.ToArray(), TheoryKey);
        var stored = h.Store.Load();
        Assert.AreEqual(RunKind.Manual, stored[RowKey("Th(1)")].RunKind);
        Assert.AreEqual(RunKind.Manual, stored[TheoryKey].RunKind);
        Assert.AreEqual(TestState.Passed, stored[TheoryKey].State);
    }

    [TestMethod]
    public async Task Manual_run_keeps_other_results_in_the_project()
    {
        var h = await CreateAsync();
        Drain(h);

        h.Core.RunTests([$"{CoreTests}|T|A"]);
        await h.Events.WaitIdleAsync();

        Assert.IsFalse(h.Events.Results.Any(r => r.Id.Method == "B" && r.State == TestState.Stale), "untouched test must not go stale");
        Assert.AreEqual(TestState.Passed, h.Store.Load()[$"{CoreTests}|T|B"].State);
    }

    [TestMethod]
    public async Task Manual_results_are_marked_and_survive_automatic_runs()
    {
        var h = await CreateAsync();
        h.Core.SetExclusions(new ExclusionSet([new ExclusionRule(CoreTests, "T", "A", null)]));
        h.Core.RunTests([$"{CoreTests}|T|A"]);
        await h.Events.WaitIdleAsync();

        var manual = h.Events.Results.Last(r => r.Id.Method == "A");
        Assert.AreEqual(TestState.Passed, manual.State);
        Assert.AreEqual(RunKind.Manual, manual.RunKind);

        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs")]);
        await h.Events.WaitIdleAsync();

        var afterAuto = h.Store.Load()[$"{CoreTests}|T|A"];
        Assert.AreEqual(RunKind.Manual, afterAuto.RunKind, "an automatic run must not replace a manual result");
        Assert.AreEqual(TestState.Stale, afterAuto.State, "the code changed since the manual run");
        Assert.AreEqual(RunKind.Auto, h.Store.Load()[$"{CoreTests}|T|B"].RunKind);
    }

    [TestMethod]
    public async Task Stale_queued_and_running_results_keep_the_last_outcome_and_message()
    {
        var h = await CreateAsync();
        h.Tests.Tests[Other] = [("O", TestState.Failed)];
        h.Tests.FailureMessage = "expected 1 but was 2";
        h.Core.RunAll();
        await h.Events.WaitIdleAsync();
        Drain(h);

        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await h.Events.WaitIdleAsync();

        var interim = h.Events.Results.Where(r => r.Id.Method == "O" && r.State is TestState.Stale or TestState.Queued).ToList();
        Assert.IsTrue(interim.Count >= 2, "stale then queued");
        Assert.IsTrue(interim.All(r => r.LastOutcome == TestState.Failed), "last outcome carried through stale and queued");
        Assert.IsTrue(interim.All(r => r.Message == "expected 1 but was 2"), "last failure message carried too");
    }

    [TestMethod]
    public async Task Excluded_tests_start_each_session_stale_with_no_result()
    {
        var exclusions = new ExclusionSet([new ExclusionRule(CoreTests, "T", "A", null)]);
        var first = await CreateAsync();
        first.Tests.Tests[CoreTests] = [("A", TestState.Failed), ("B", TestState.Passed)];
        first.Tests.FailureMessage = "boom";
        first.Core.SetExclusions(exclusions);
        first.Core.RunTests([$"{CoreTests}|T|A"]);
        await first.Events.WaitIdleAsync();
        Assert.AreEqual(RunKind.Manual, first.Store.Load()[$"{CoreTests}|T|A"].RunKind, "manual result kept during the session");
        await first.Core.DisposeAsync();

        // Restart: the plugin initialises the engine, then immediately re-sends its exclusions.
        var second = await CreateAsync(store: first.Store, start: false);
        await second.Core.StartAsync(CancellationToken.None);
        var shownAtStartup = second.Events.Results.Last(r => r.Id.Method == "A");
        second.Core.SetExclusions(exclusions);
        await second.Events.WaitIdleAsync();

        Assert.AreEqual(TestState.Stale, shownAtStartup.State);
        Assert.IsNull(shownAtStartup.LastOutcome, "no previous result shown for an excluded test");
        var a = second.Store.Load()[$"{CoreTests}|T|A"];
        Assert.AreEqual(RunKind.Auto, a.RunKind);
        Assert.IsNull(a.LastOutcome);
        Assert.IsNull(a.Message);
        Assert.AreEqual(TestState.Passed, second.Store.Load()[$"{CoreTests}|T|B"].State, "non-excluded tests run as normal");
    }

    [TestMethod]
    public async Task Paused_reports_how_many_changed_files_are_waiting()
    {
        var h = await CreateAsync();
        h.Core.Pause();
        await Task.Delay(300);
        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs"), Abs(h, "src/Core/Other.cs")]);
        await Task.Delay(300);
        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await Task.Delay(300);

        var paused = h.Events.States.Where(s => s.state == EngineState.Paused).Select(s => s.queued).ToList();
        CollectionAssert.AreEqual(new[] { 0, 2, 3 }, paused, "count updates as changes arrive while paused");
    }

    [TestMethod]
    public async Task Paused_count_only_includes_files_the_workspace_tracks()
    {
        var h = await CreateAsync();
        h.Ws.TracksPath = p => !p.Contains("/.git/");
        h.Core.Pause();
        await Task.Delay(300);
        h.Core.FilesChanged([Abs(h, "src/Core/Calc.cs"), Abs(h, ".git/index"), Abs(h, ".git/logs/HEAD")]);
        await Task.Delay(300);

        Assert.AreEqual(1, h.Events.States.Last(s => s.state == EngineState.Paused).queued);
    }

    [TestMethod]
    public async Task Dispose_twice_does_not_throw()
    {
        var h = await CreateAsync();
        await h.Core.DisposeAsync();
        await h.Core.DisposeAsync();
    }

    [TestMethod]
    public async Task A_steady_stream_of_changes_cannot_hold_off_a_cycle_forever()
    {
        var h = await CreateAsync();
        h.Core.MaxDebounce = TimeSpan.FromMilliseconds(300);
        Drain(h);

        // A change every 30 ms never leaves the 80 ms quiet period the debounce waits for.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(1.5);
        while (DateTime.UtcNow < until && h.Build.Builds.IsEmpty)
        {
            h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
            await Task.Delay(30);
        }

        Assert.IsFalse(h.Build.Builds.IsEmpty, "a cycle starts once the longest debounce wait has passed");
    }

    [TestMethod]
    public async Task An_interrupted_cycle_does_not_rerun_test_projects_that_had_finished()
    {
        var h = await CreateAsync();
        Drain(h);
        var coreTestsStarted = new TaskCompletionSource();
        var otherFinished = new TaskCompletionSource();
        var calls = 0;
        h.Tests.RunGate = async (project, ct) =>
        {
            if (project == Other) { otherFinished.TrySetResult(); return; }
            if (Interlocked.Increment(ref calls) != 1) return;
            coreTestsStarted.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        h.Core.RunAll();
        await Task.WhenAll(coreTestsStarted.Task, otherFinished.Task).WaitAsync(Wait);
        await Task.Delay(50); // let Other's run report back
        h.Core.FilesChanged([Abs(h, "tests/Core.Tests/CalcTests.cs")]); // a change to Core.Tests interrupts the cycle
        await h.Events.WaitIdleAsync();

        Assert.AreEqual(1, h.Tests.Runs.Count(r => r == Other), "Other finished before the interruption, so it is not run again");
        Assert.AreEqual(2, h.Tests.Runs.Count(r => r == CoreTests), "Core.Tests was interrupted, so it runs again");
        CollectionAssert.DoesNotContain(h.Build.Builds.Last(), Other, "Other is not rebuilt either");
    }

    [TestMethod]
    public async Task A_retry_after_a_failed_cycle_does_not_interrupt_a_later_cycle()
    {
        var h = await CreateAsync();
        Drain(h);
        h.Build.RestoreFailuresRemaining = 1;
        var interrupted = false;
        var calls = 0;
        h.Build.Gate = async ct =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            try { await Task.Delay(500, ct); } // outlasts the 200 ms retry the failed cycle arms
            catch (OperationCanceledException) { interrupted = true; throw; }
        };

        h.Core.FilesChanged([Abs(h, "src/Core/Core.csproj")]);
        await h.Events.WaitIdleAsync(); // the failed cycle
        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await h.Events.WaitIdleAsync();

        Assert.IsFalse(interrupted, "the retry timer found no new work, so the running cycle carried on");
        Assert.AreEqual(1, h.Build.Builds.Count);
    }

    [TestMethod]
    public async Task A_malformed_test_key_does_not_break_later_cycles()
    {
        var h = await CreateAsync();
        Drain(h);

        h.Core.RunTests(["not-a-test-key"]);
        h.Core.FilesChanged([Abs(h, "tests/Other.Tests/OtherTests.cs")]);
        await h.Events.WaitIdleAsync();

        Assert.IsFalse(h.Events.Log.Any(l => l.StartsWith("error:")), string.Join(" | ", h.Events.Log));
        CollectionAssert.Contains(h.Tests.Runs.ToArray(), Other);
    }

    [TestMethod]
    public async Task Failing_to_save_results_is_reported_but_not_retried()
    {
        var root = TempDir.Create();
        File.WriteAllText(Path.Combine(root, "blocker"), ""); // a file where the results folder should be
        var h = await CreateAsync(store: new ResultStore(Path.Combine(root, "blocker", "results.json")));
        await Task.Delay(500); // a failed cycle would retry after 200 ms

        Assert.AreEqual(1, h.Build.Builds.Count, "the cycle is not rebuilt and rerun because saving failed");
        Assert.IsTrue(h.Events.Log.Any(l => l.StartsWith("warning:") && l.Contains("save")), string.Join(" | ", h.Events.Log));
        Assert.IsFalse(h.Events.Log.Any(l => l.StartsWith("error:")), string.Join(" | ", h.Events.Log));
    }

    [TestMethod]
    public async Task When_the_test_host_crashes_the_running_test_fails_and_queued_ones_go_back_to_stale()
    {
        var h = await CreateAsync();
        Drain(h);
        h.Tests.CrashWhileRunning = "A";

        h.Core.FilesChanged([Abs(h, "tests/Core.Tests/CalcTests.cs")]);
        await h.Events.WaitIdleAsync();

        var last = h.Events.Results.Reverse().DistinctBy(r => r.Id.Key).ToDictionary(r => r.Id.Method!);
        Assert.AreEqual(TestState.Failed, last["A"].State, "A was running when the host died");
        StringAssert.Contains(last["A"].Message, "Test host exited with code 134");
        Assert.AreEqual(TestState.Stale, last["B"].State, "B never ran: no new result");
        Assert.AreEqual(TestState.Passed, last["B"].LastOutcome, "B still shows its previous outcome");
        var saved = h.Store.Load();
        Assert.AreEqual(TestState.Failed, saved[$"{CoreTests}|T|A"].State);
        Assert.AreEqual(TestState.Stale, saved[$"{CoreTests}|T|B"].State);
    }

    [TestMethod]
    public async Task Results_persisted_after_cycle()
    {
        var h = await CreateAsync();
        var saved = h.Store.Load();
        Assert.AreEqual(TestState.Passed, saved[$"{CoreTests}|T|A"].State);
    }

    // ---- coverage ------------------------------------------------------------------------------------------

    private const string CalcCs = "src/Core/Calc.cs";

    private sealed class FakeCoverageRun(TestProjectPass? pass) : ICoverageRun
    {
        public string TargetPath => "/copy/app.dll";
        public TestProjectPass? Pass => pass;
        public volatile bool Disposed;
        public Task ClassFinishedAsync(string testClass, IReadOnlyList<TestResultUpdate> results, CancellationToken ct) => Task.CompletedTask;
        public Task FinishedAsync(RunAlone runAlone, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class FakeCoverageFactory : ICoverageRunFactory
    {
        public CoverageAvailability Availability { get; set; } = new(true, null);
        public ConcurrentQueue<string> Started { get; } = new();
        public ConcurrentBag<FakeCoverageRun> Runs { get; } = [];
        public Func<ProjectInfo, TestProjectPass?> PassFor { get; set; } = _ => null;
        public HashSet<string> Covered { get; } = [CoreTests];

        public Task<CoverageAvailability> CheckAsync(CancellationToken ct) => Task.FromResult(Availability);

        public Task<ICoverageRun?> StartAsync(ProjectInfo project, ProjectGraph graph, CancellationToken ct)
        {
            Started.Enqueue(project.RepoRelativePath);
            if (!Covered.Contains(project.RepoRelativePath)) return Task.FromResult<ICoverageRun?>(null);
            var run = new FakeCoverageRun(PassFor(project));
            Runs.Add(run);
            return Task.FromResult<ICoverageRun?>(run);
        }
    }

    private static TestProjectPass CalcPass(string testProject = CoreTests) => new(
        testProject,
        [new ClassCoverage("T", new Dictionary<string, IReadOnlySet<int>> { [CalcCs] = new HashSet<int> { 1, 2 } })],
        new Dictionary<string, IReadOnlySet<int>> { [CalcCs] = new HashSet<int> { 1, 2, 3 } },
        new Dictionary<string, IReadOnlySet<int>>(), new HashSet<string>(),
        new Dictionary<string, string> { [CalcCs] = "h" }, new HashSet<string> { Core });

    [TestMethod]
    public async Task Start_reports_coverage_availability_once()
    {
        var factory = new FakeCoverageFactory { Availability = new CoverageAvailability(false, "install it") };

        var h = await CreateAsync(coverage: factory);

        var status = h.Events.CoverageStatuses.Single();
        Assert.IsFalse(status.Available);
        Assert.AreEqual("install it", status.Message);
    }

    [TestMethod]
    public async Task A_successful_pass_is_merged_and_sent_as_complete_markup_with_absolute_repo_paths()
    {
        var factory = new FakeCoverageFactory { PassFor = _ => CalcPass() };

        var h = await CreateAsync(coverage: factory);

        var file = h.Events.CoverageUpdates.Last().Single();
        Assert.AreEqual(Abs(h, CalcCs), file.Path);
        Assert.IsFalse(file.Stale);
        CollectionAssert.AreEqual(new[] { 1, 2 }, file.Passing.ToArray());
        CollectionAssert.AreEqual(new[] { 3 }, file.NotCovered.ToArray());
    }

    [TestMethod]
    public async Task A_failed_pass_changes_nothing_and_leaves_the_previous_markup_stale()
    {
        var factory = new FakeCoverageFactory { PassFor = _ => CalcPass() };
        var h = await CreateAsync(coverage: factory);
        factory.PassFor = _ => null;

        h.Core.RunAll();
        await h.Events.WaitIdleAsync();

        var file = h.Events.CoverageUpdates.Last().Single();
        Assert.IsTrue(file.Stale, "planning the cycle made the old coverage stale, and no new pass replaced it");
        CollectionAssert.AreEqual(new[] { 1, 2 }, file.Passing.ToArray());
    }

    [TestMethod]
    public async Task A_later_pass_replaces_stale_with_fresh()
    {
        var factory = new FakeCoverageFactory { PassFor = _ => CalcPass() };
        var h = await CreateAsync(coverage: factory);

        h.Core.RunAll();
        await h.Events.WaitIdleAsync();

        Assert.IsTrue(h.Events.CoverageUpdates.Any(u => u.Any(f => f.Stale)), "it went stale while the cycle ran");
        Assert.IsFalse(h.Events.CoverageUpdates.Last().Single().Stale);
    }

    [TestMethod]
    public async Task Coverage_run_is_disposed_even_when_the_cycle_is_cancelled()
    {
        var factory = new FakeCoverageFactory { PassFor = _ => CalcPass() };
        var h = await CreateAsync(coverage: factory);
        var running = new TaskCompletionSource();
        h.Tests.RunGate = async (project, ct) =>
        {
            if (project != CoreTests) return;
            running.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        var before = factory.Runs.Count;

        h.Core.RunAll();
        await running.Task.WaitAsync(Wait);
        h.Core.Pause();

        var deadline = DateTime.UtcNow + Wait;
        while (factory.Runs.Count(r => r.Disposed) < factory.Runs.Count && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.IsTrue(factory.Runs.Count > before);
        Assert.IsTrue(factory.Runs.All(r => r.Disposed), "every coverage run was disposed");
    }

    [TestMethod]
    public async Task Persisted_coverage_is_restored_stale_and_sent_once_the_graph_is_known()
    {
        var root = TempDir.Create();
        var coverageStore = new CoverageStore(Path.Combine(root, "coverage.json"));
        coverageStore.Save([CalcPass()]);

        var h = await CreateAsync(coverage: new FakeCoverageFactory(), coverageStore: coverageStore);

        var first = h.Events.CoverageUpdates.First().Single();
        Assert.IsTrue(first.Stale, "restored coverage is stale until a pass replaces it");
        CollectionAssert.AreEqual(new[] { 1, 2 }, first.Passing.ToArray());
    }

    [TestMethod]
    public async Task Coverage_is_saved_with_the_results()
    {
        var root = TempDir.Create();
        var coverageStore = new CoverageStore(Path.Combine(root, "coverage.json"));

        await CreateAsync(coverage: new FakeCoverageFactory { PassFor = _ => CalcPass() }, coverageStore: coverageStore);

        Assert.AreEqual(CoreTests, coverageStore.Load().Single().TestProject);
    }

    [TestMethod]
    public async Task Without_a_coverage_factory_nothing_is_sent()
    {
        var h = await CreateAsync();

        Assert.AreEqual(0, h.Events.CoverageUpdates.Count);
        Assert.AreEqual(0, h.Events.CoverageStatuses.Count);
    }

    [TestMethod]
    public async Task Not_covered_is_withheld_for_assemblies_referenced_by_a_test_project_without_a_pass()
    {
        const string More = "tests/More.Tests/More.Tests.csproj";
        var factory = new FakeCoverageFactory { PassFor = _ => CalcPass() };   // More.Tests is never covered: no run for it
        var h = await CreateAsync(start: false, coverage: factory, extraProjects: [ProjectGraphTests.P(More, test: true, refs: [Core])]);
        h.Tests.Tests[More] = [("M", TestState.Passed)];

        await h.Core.StartAsync(CancellationToken.None);
        await h.Events.WaitIdleAsync();

        var file = h.Events.CoverageUpdates.Last().Single();
        Assert.AreEqual(0, file.NotCovered.Count, "More.Tests covers Core but has no pass, so line 3 is unknown, not uncovered");
        CollectionAssert.AreEqual(new[] { 1, 2 }, file.Passing.ToArray());
    }

    // ---- selective reruns ----------------------------------------------------------------------------------

    private static string Original() => string.Join("\n", Enumerable.Range(1, 25).Select(i => $"l{i}")) + "\n";

    private static string Changed(string text, int line)
    {
        var lines = text.Split('\n');
        lines[line - 1] = "changed" + line;
        return string.Join("\n", lines);
    }

    private static string Key(string cls, string method) => $"{CoreTests}|{cls}|{method}";

    /// <summary>Test classes TA and TC hit production class Ns.X (lines 3-10 of Calc.cs); TB, TC and TD hit Ns.Y (lines 12-20); TE hits only Ns.Z, which nothing here edits.</summary>
    private static TestProjectPass SelPass(string text, params string[] only)
    {
        var all = new Dictionary<string, string[]> { ["TA"] = ["Ns.X"], ["TB"] = ["Ns.Y"], ["TC"] = ["Ns.X", "Ns.Y"], ["TD"] = ["Ns.Y"], ["TE"] = ["Ns.Z"] };
        return new(CoreTests,
            all.Where(c => only.Length == 0 || only.Contains(c.Key))
                .Select(c => new ClassCoverage(c.Key, new Dictionary<string, IReadOnlySet<int>> { [CalcCs] = new HashSet<int> { 3 } }, c.Value.ToHashSet())).ToList(),
            new Dictionary<string, IReadOnlySet<int>> { [CalcCs] = Enumerable.Range(3, 18).ToHashSet() },
            new Dictionary<string, IReadOnlySet<int>>(), new HashSet<string>(),
            new Dictionary<string, string> { [CalcCs] = ContentHash.Of(text) }, new HashSet<string> { Core },
            ClassRanges: new Dictionary<string, IReadOnlyList<ClassRange>> { [CalcCs] = [new ClassRange("Ns.X", 3, 10), new ClassRange("Ns.Y", 12, 20)] });
    }

    private static void WriteMirror(Harness h, string rel, string text)
    {
        var path = h.Map.MirrorPath(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>Forgets idle signals from cycles that already finished, so the next wait is for the next cycle.</summary>
    private static void ForgetIdle(Harness h)
    {
        while (h.Events.IdleSignal.Wait(0)) { }
    }

    private static async Task SaveAsync(Harness h, string rel)
    {
        ForgetIdle(h);
        h.Ws.ForgetMirror();
        h.Core.FilesChanged([Path.Combine(h.Root, rel)]);
        await h.Events.WaitIdleAsync();
    }

    /// <summary>Five test classes in Core.Tests (A in TA ... E in TE), a covering factory that serves a full pass, and the mirror holding the original text.</summary>
    private static async Task<(Harness H, FakeCoverageFactory Factory)> SelectiveAsync(Action<FakeTests, PathMap>? configure = null)
    {
        var factory = new FakeCoverageFactory { PassFor = _ => SelPass(Original()) };
        var h = await CreateAsync(coverage: factory, configureTests: (t, map) =>
        {
            t.Tests[CoreTests] = [("A", TestState.Passed), ("B", TestState.Passed), ("C", TestState.Passed), ("D", TestState.Passed), ("E", TestState.Passed)];
            foreach (var (m, c) in new[] { ("A", "TA"), ("B", "TB"), ("C", "TC"), ("D", "TD"), ("E", "TE") }) t.Classes[m] = c;
            configure?.Invoke(t, map);
        });
        WriteMirror(h, CalcCs, Original());
        h.Ws.PreviousOf = _ => Original();
        Drain(h);
        ForgetIdle(h);
        h.Ws.ForgetMirror();
        return (h, factory);
    }

    [TestMethod]
    public async Task An_edit_in_one_production_class_runs_only_the_tests_hitting_it()
    {
        var (h, factory) = await SelectiveAsync();
        var edited = Changed(Original(), 5);
        WriteMirror(h, CalcCs, edited);
        factory.PassFor = _ => SelPass(edited, "TA", "TC");

        await SaveAsync(h, CalcCs);

        CollectionAssert.AreEquivalent(new[] { Key("TA", "A"), Key("TC", "C") }, h.Tests.Executed.ToArray());
        Assert.IsFalse(h.Events.Results.Any(r => r.Id.Key == Key("TB", "B")), "tests of classes that did not run are left alone");
    }

    [TestMethod]
    public async Task A_selective_run_merges_its_coverage_and_the_next_edit_still_selects()
    {
        var (h, factory) = await SelectiveAsync();
        var first = Changed(Original(), 5);
        WriteMirror(h, CalcCs, first);
        factory.PassFor = _ => SelPass(first, "TA", "TC");
        await SaveAsync(h, CalcCs);
        Assert.IsFalse(h.Events.CoverageUpdates.Last().Single().Stale, "the merged pass is fresh");
        Drain(h);

        var second = Changed(first, 14);
        WriteMirror(h, CalcCs, second);
        h.Ws.PreviousOf = _ => first;
        factory.PassFor = _ => SelPass(second, "TB", "TC", "TD");
        await SaveAsync(h, CalcCs);

        CollectionAssert.AreEquivalent(new[] { Key("TB", "B"), Key("TC", "C"), Key("TD", "D") }, h.Tests.Executed.ToArray());
    }

    [TestMethod]
    public async Task A_failed_partial_coverage_run_makes_the_next_edit_run_the_whole_project()
    {
        var (h, factory) = await SelectiveAsync();
        var first = Changed(Original(), 5);
        WriteMirror(h, CalcCs, first);
        factory.PassFor = _ => null;
        await SaveAsync(h, CalcCs);
        Drain(h);

        var second = Changed(first, 14);
        WriteMirror(h, CalcCs, second);
        h.Ws.PreviousOf = _ => first;
        factory.PassFor = _ => SelPass(second);
        await SaveAsync(h, CalcCs);

        Assert.AreEqual(5, h.Tests.Executed.Count, "the pass was left stale, so every test ran");
    }

    [TestMethod]
    public async Task An_interrupted_cycle_hands_the_first_previous_text_to_the_next()
    {
        var (h, factory) = await SelectiveAsync();
        var one = Changed(Original(), 14);
        var two = Changed(one, 5);
        var asked = 0;
        h.Ws.PreviousOf = _ => asked++ == 0 ? Original() : one;
        var gated = false;
        h.Ws.SyncGate = ct => { if (gated) return Task.CompletedTask; gated = true; return Task.Delay(Timeout.Infinite, ct); };
        WriteMirror(h, CalcCs, one);
        h.Core.FilesChanged([Abs(h, CalcCs)]);
        for (var i = 0; i < 100 && !h.Ws.Calls.Any(c => c.StartsWith("sync:", StringComparison.Ordinal)); i++) await Task.Delay(50);
        WriteMirror(h, CalcCs, two);
        factory.PassFor = _ => SelPass(two, "TA", "TB", "TC", "TD");

        await SaveAsync(h, CalcCs);

        CollectionAssert.AreEquivalent(new[] { Key("TA", "A"), Key("TB", "B"), Key("TC", "C"), Key("TD", "D") }, h.Tests.Executed.ToArray(),
            "both edits count (line 14 is in Ns.Y, line 5 in Ns.X), and TE hits neither");
    }

    [TestMethod]
    public async Task A_reconcile_runs_the_whole_project()
    {
        var (h, _) = await SelectiveAsync();
        WriteMirror(h, CalcCs, Changed(Original(), 5));
        h.Ws.ReconcileResult = [CalcCs];

        h.Core.FilesChanged(Enumerable.Range(0, EngineCore.ReconcileThreshold + 1).Select(i => Abs(h, $"src/Other/F{i}.cs")).ToList());
        await h.Events.WaitIdleAsync();

        Assert.AreEqual(5, h.Tests.Executed.Count);
    }

    [TestMethod]
    public async Task A_failing_test_class_is_rerun_with_the_selection()
    {
        var (h, factory) = await SelectiveAsync();
        h.Tests.Tests[CoreTests] = [("A", TestState.Passed), ("B", TestState.Failed), ("C", TestState.Passed), ("D", TestState.Passed), ("E", TestState.Passed)];
        h.Core.RunAll();
        await h.Events.WaitIdleAsync();
        Drain(h);
        var edited = Changed(Original(), 5);
        WriteMirror(h, CalcCs, edited);
        factory.PassFor = _ => SelPass(edited, "TA", "TB", "TC");

        await SaveAsync(h, CalcCs);

        CollectionAssert.AreEquivalent(new[] { Key("TA", "A"), Key("TB", "B"), Key("TC", "C") }, h.Tests.Executed.ToArray(), "TB failed earlier; TD never hit Ns.X");
    }

    [TestMethod]
    public async Task An_edited_test_file_reruns_only_the_classes_declared_in_it()
    {
        var (h, factory) = await SelectiveAsync((t, map) => t.FilePaths["A"] = map.RepoPath("tests/Core.Tests/CalcTests.cs"));
        factory.PassFor = _ => SelPass(Original(), "TA");

        await SaveAsync(h, "tests/Core.Tests/CalcTests.cs");

        CollectionAssert.AreEquivalent(new[] { Key("TA", "A") }, h.Tests.Executed.ToArray());
    }

    [TestMethod]
    public async Task A_new_test_file_with_no_known_class_runs_the_whole_project()
    {
        var (h, _) = await SelectiveAsync();

        await SaveAsync(h, "tests/Core.Tests/Brand.cs");

        Assert.AreEqual(5, h.Tests.Executed.Count);
    }

    // ---- idle full run -------------------------------------------------------------------------------------

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.IsTrue(condition(), what);
    }

    private static bool FullRunHappened(Harness h) => h.Tests.Executed.Contains(Key("TE", "E"));

    [TestMethod]
    public async Task Idle_after_a_selective_run_triggers_a_full_run()
    {
        var (h, factory) = await SelectiveAsync();
        h.Core.IdleFullRun = TimeSpan.FromMilliseconds(400);
        var edited = Changed(Original(), 5);
        WriteMirror(h, CalcCs, edited);
        factory.PassFor = _ => SelPass(edited, "TA", "TC");

        await SaveAsync(h, CalcCs);
        Assert.IsFalse(FullRunHappened(h), "the selective run does not include TE");

        await WaitUntilAsync(() => FullRunHappened(h), "a full run follows once nothing has been saved for the idle period");
    }

    [TestMethod]
    public async Task No_full_run_when_nothing_selective_ran_since_the_last_full_pass()
    {
        var (h, _) = await SelectiveAsync();
        h.Core.IdleFullRun = TimeSpan.FromMilliseconds(300);
        await SaveAsync(h, "tests/Core.Tests/Brand.cs");   // no known class: the whole project ran, not a selection
        Drain(h);

        await Task.Delay(1500);

        Assert.AreEqual(0, h.Tests.Executed.Count);
    }

    [TestMethod]
    public async Task A_save_restarts_the_idle_clock()
    {
        var (h, factory) = await SelectiveAsync();
        h.Core.IdleFullRun = TimeSpan.FromMilliseconds(1200);
        var text = Original();
        for (var i = 0; i < 4; i++)
        {
            var previous = text;
            text = Changed(text, 5 + i);   // a different line each time: Ns.X spans lines 3-10
            WriteMirror(h, CalcCs, text);
            h.Ws.PreviousOf = _ => previous;
            factory.PassFor = _ => SelPass(text, "TA", "TC");
            await SaveAsync(h, CalcCs);
            await Task.Delay(500);
        }

        Assert.IsFalse(FullRunHappened(h), "saves every ~600 ms kept pushing the 1200 ms idle clock back");
        await WaitUntilAsync(() => FullRunHappened(h), "after the last save the idle run happens");
    }

    [TestMethod]
    public async Task A_paused_engine_does_not_run_everything_until_resumed()
    {
        var (h, factory) = await SelectiveAsync();
        h.Core.IdleFullRun = TimeSpan.FromMilliseconds(300);
        var edited = Changed(Original(), 5);
        WriteMirror(h, CalcCs, edited);
        factory.PassFor = _ => SelPass(edited, "TA", "TC");
        await SaveAsync(h, CalcCs);
        h.Core.Pause();

        await Task.Delay(1200);
        Assert.IsFalse(FullRunHappened(h), "paused");

        h.Core.Resume();
        await WaitUntilAsync(() => FullRunHappened(h), "resuming restarts the idle clock and the full run follows");
    }
}
