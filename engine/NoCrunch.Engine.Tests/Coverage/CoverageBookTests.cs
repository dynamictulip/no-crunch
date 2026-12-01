using NoCrunch.Engine.Coverage;

namespace NoCrunch.Engine.Tests.Coverage;

[TestClass]
public class CoverageBookTests
{
    private const string Prod = "src/Prod.csproj";
    private const string File1 = "src/Prod/A.cs";

    private static IReadOnlySet<int> Set(params int[] lines) => lines.ToHashSet();

    private sealed record Spec(string Name, int[] Executable, int[] Hit);

    private static TestProjectPass Pass(string testProject = "tests/T1.csproj", params Spec[] classes) => new(
        testProject,
        classes.Select(c => new ClassCoverage(c.Name, new Dictionary<string, IReadOnlySet<int>> { [File1] = c.Hit.ToHashSet() })).ToList(),
        new Dictionary<string, IReadOnlySet<int>> { [File1] = classes.SelectMany(c => c.Executable).ToHashSet() },
        new Dictionary<string, IReadOnlySet<int>>(), new HashSet<string>(),
        new Dictionary<string, string> { [File1] = "h" }, new HashSet<string> { Prod });

    private static Spec Class(string name, int[] executable, int[] hit) => new(name, executable, hit);

    private static IReadOnlyList<FileMarkup> Markup(CoverageBook book, params string[] coveringTestProjects) =>
        book.Markup(_ => new HashSet<string> { Prod }, _ => coveringTestProjects.Length == 0 ? new HashSet<string> { "tests/T1.csproj" } : coveringTestProjects.ToHashSet());

    private static CoverageBook BookWith(TestProjectPass pass)
    {
        var book = new CoverageBook();
        book.Replace(pass);
        return book;
    }

    private static readonly IReadOnlySet<string> RerunA = new HashSet<string> { "A" };

    [TestMethod]
    public void Merge_replaces_only_rerun_classes()
    {
        var book = BookWith(Pass(classes: [Class("A", [1, 2, 3, 4], [1, 2]), Class("B", [3], [3])]));

        book.Merge(Pass(classes: Class("A", [1, 2, 3, 4], [2])), RerunA);

        var m = Markup(book).Single();
        CollectionAssert.AreEqual(new[] { 2, 3 }, m.Passing.ToArray());
        CollectionAssert.AreEqual(new[] { 1, 4 }, m.NotCovered.ToArray());
    }

    [TestMethod]
    public void Merge_drops_a_rerun_class_that_produced_no_results()
    {
        var book = BookWith(Pass(classes: [Class("A", [1, 2, 4], [1]), Class("Gone", [4], [4])]));

        book.Merge(Pass(classes: Class("A", [1, 2, 4], [1])), new HashSet<string> { "A", "Gone" });

        CollectionAssert.AreEqual(new[] { 1 }, Markup(book).Single().Passing.ToArray());
        Assert.IsFalse(book.PassFor("tests/T1.csproj")!.Classes.Any(c => c.TestClass == "Gone"));
    }

    [TestMethod]
    public void Merge_replaces_a_class_that_ran_even_when_it_was_not_listed_as_rerun()
    {
        var book = BookWith(Pass(classes: Class("A", [1, 2, 3], [1, 2])));

        book.Merge(Pass(classes: Class("A", [1, 2, 3], [3])), new HashSet<string>());

        Assert.AreEqual(1, book.PassFor("tests/T1.csproj")!.Classes.Count(c => c.TestClass == "A"));
        CollectionAssert.AreEqual(new[] { 3 }, Markup(book).Single().Passing.ToArray());
    }

    [TestMethod]
    public void Merge_without_an_existing_pass_is_ignored()
    {
        var book = new CoverageBook();

        book.Merge(Pass(classes: Class("A", [1], [1])), RerunA);

        Assert.IsNull(book.PassFor("tests/T1.csproj"));
    }

    [TestMethod]
    public void Merge_clears_stale()
    {
        var book = BookWith(Pass(classes: Class("A", [1], [1])));
        book.MarkStale(new HashSet<string> { "tests/T1.csproj" });

        book.Merge(Pass(classes: Class("A", [1], [1])), RerunA);

        Assert.IsFalse(book.PassFor("tests/T1.csproj")!.Stale);
    }

    [TestMethod]
    public void Merge_marks_a_changed_file_partial_and_shows_no_not_covered_lines_for_it()
    {
        var book = BookWith(Pass(classes: [Class("A", [1, 2, 3, 4], [1]), Class("B", [3], [3])]));
        var partial = Pass(classes: Class("A", [1, 2, 3, 4], [2])) with
        {
            FileHashes = new Dictionary<string, string> { [File1] = "h2" },
        };

        book.Merge(partial, RerunA);

        var merged = book.PassFor("tests/T1.csproj")!;
        CollectionAssert.AreEquivalent(new[] { File1 }, merged.PartialFiles!.ToArray());
        Assert.AreEqual("h2", merged.FileHashes[File1]);
        var m = Markup(book).Single();
        CollectionAssert.AreEqual(new[] { 2 }, m.Passing.ToArray());
        CollectionAssert.AreEqual(Array.Empty<int>(), m.NotCovered.ToArray());
    }

    [TestMethod]
    public void Line_hit_by_passing_class_is_passing()
    {
        var book = new CoverageBook();
        book.Replace(Pass(classes: Class("C", [1, 2, 3], [1, 2])));

        var m = Markup(book).Single();

        Assert.AreEqual(File1, m.Path);
        Assert.AreEqual("h", m.Hash);
        CollectionAssert.AreEqual(new[] { 1, 2 }, m.Passing.ToArray());
        CollectionAssert.AreEqual(Array.Empty<int>(), m.Failing.ToArray());
    }

    [TestMethod]
    public void Line_in_failing_hit_is_failing_even_if_also_hit_by_passing()
    {
        var book = new CoverageBook();
        book.Replace(Pass(classes: Class("C", [1, 2, 3], [1, 2])) with { FailingHit = new Dictionary<string, IReadOnlySet<int>> { [File1] = Set(2) } });

        var m = Markup(book).Single();

        CollectionAssert.AreEqual(new[] { 2 }, m.Failing.ToArray());
        CollectionAssert.AreEqual(new[] { 1 }, m.Passing.ToArray());
    }

    [TestMethod]
    public void Executable_line_hit_by_nothing_is_not_covered_when_all_covering_test_projects_have_a_pass()
    {
        var book = new CoverageBook();
        book.Replace(Pass(classes: Class("C", [1, 2, 3], [1, 2])));

        CollectionAssert.AreEqual(new[] { 3 }, Markup(book).Single().NotCovered.ToArray());
    }

    [TestMethod]
    public void Unhit_line_gets_no_marker_while_a_covering_test_project_has_no_pass()
    {
        var book = new CoverageBook();
        book.Replace(Pass(classes: Class("C", [1, 2, 3], [1, 2])));

        var m = Markup(book, "tests/T1.csproj", "tests/T2.csproj").Single();

        Assert.AreEqual(0, m.NotCovered.Count);
        CollectionAssert.AreEqual(new[] { 1, 2 }, m.Passing.ToArray());
    }

    [TestMethod]
    public void Unhit_line_gets_no_marker_when_the_assembly_was_not_instrumented_in_a_pass()
    {
        var book = new CoverageBook();
        book.Replace(Pass(classes: Class("C", [1, 2, 3], [1, 2])) with { Assemblies = new HashSet<string>() });

        Assert.AreEqual(0, Markup(book).Single().NotCovered.Count);
    }

    [TestMethod]
    public void Lines_hit_by_a_class_with_an_unrefined_failure_get_no_marker_unless_in_failing_hit()
    {
        var book = new CoverageBook();
        book.Replace(Pass(classes: [Class("Bad", [1, 2, 3, 4], [1, 2]), Class("Good", [1, 2, 3, 4], [3])]) with
        {
            UnrefinedFailingClasses = new HashSet<string> { "Bad" },
            FailingHit = new Dictionary<string, IReadOnlySet<int>> { [File1] = Set(2) },
        });

        var m = Markup(book).Single();

        CollectionAssert.AreEqual(new[] { 2 }, m.Failing.ToArray());
        CollectionAssert.AreEqual(new[] { 3 }, m.Passing.ToArray());   // line 1 is hit by Bad only: no marker
        CollectionAssert.AreEqual(new[] { 4 }, m.NotCovered.ToArray());
    }

    [TestMethod]
    public void Replace_swaps_one_test_projects_contribution_and_keeps_the_others()
    {
        var book = new CoverageBook();
        book.Replace(Pass("tests/T1.csproj", Class("C", [1, 2, 3], [1])));
        book.Replace(Pass("tests/T2.csproj", Class("C", [1, 2, 3], [2])));
        book.Replace(Pass("tests/T1.csproj", Class("C", [1, 2, 3], [3])));

        var m = Markup(book, "tests/T1.csproj", "tests/T2.csproj").Single();

        CollectionAssert.AreEqual(new[] { 2, 3 }, m.Passing.ToArray());
        CollectionAssert.AreEqual(new[] { 1 }, m.NotCovered.ToArray());
    }

    [TestMethod]
    public void Markup_is_stale_when_any_contributing_pass_is_stale()
    {
        var book = new CoverageBook();
        book.Replace(Pass("tests/T1.csproj", Class("C", [1, 2], [1])));
        book.Replace(Pass("tests/T2.csproj", Class("C", [1, 2], [2])) with { Stale = true });

        Assert.IsTrue(Markup(book, "tests/T1.csproj", "tests/T2.csproj").Single().Stale);
    }

    [TestMethod]
    public void MarkStale_reports_whether_anything_changed()
    {
        var book = new CoverageBook();
        book.Replace(Pass(classes: Class("C", [1], [1])));
        var stale = new HashSet<string> { "tests/T1.csproj" };

        Assert.IsTrue(book.MarkStale(stale));
        Assert.IsFalse(book.MarkStale(stale));
        Assert.IsFalse(book.MarkStale(new HashSet<string> { "tests/Other.csproj" }));
        Assert.IsTrue(Markup(book).Single().Stale);
    }

    [TestMethod]
    public void Replace_clears_stale()
    {
        var book = new CoverageBook();
        book.Replace(Pass(classes: Class("C", [1], [1])));
        book.MarkStale(new HashSet<string> { "tests/T1.csproj" });
        book.Replace(Pass(classes: Class("C", [1], [1])));

        Assert.IsFalse(Markup(book).Single().Stale);
    }

    [TestMethod]
    public void When_passes_disagree_on_a_files_hash_the_fresh_pass_is_shown_stale()
    {
        var book = new CoverageBook();
        book.Replace(Pass("tests/T1.csproj", Class("C", [1, 2], [1])));
        book.MarkStale(new HashSet<string> { "tests/T1.csproj" });
        book.Replace(Pass("tests/T2.csproj", Class("C", [1, 2], [2])) with { FileHashes = new Dictionary<string, string> { [File1] = "other" } });

        var m = Markup(book, "tests/T1.csproj", "tests/T2.csproj").Single();

        Assert.AreEqual("other", m.Hash);
        Assert.IsTrue(m.Stale, "another pass is still on the old text");
        CollectionAssert.AreEqual(new[] { 2 }, m.Passing.ToArray());
    }

    [TestMethod]
    public void When_only_stale_passes_disagree_on_a_files_hash_the_file_is_still_shown_stale()
    {
        var book = new CoverageBook();
        book.Replace(Pass("tests/T1.csproj", Class("C", [1], [1])));
        book.Replace(Pass("tests/T2.csproj", Class("C", [1], [1])) with { FileHashes = new Dictionary<string, string> { [File1] = "other" } });
        book.MarkStale(new HashSet<string> { "tests/T1.csproj", "tests/T2.csproj" });

        var m = Markup(book, "tests/T1.csproj", "tests/T2.csproj").Single();

        Assert.IsTrue(m.Stale);
    }

    [TestMethod]
    public void Restore_marks_passes_stale()
    {
        var book = new CoverageBook();
        book.Restore([Pass(classes: Class("C", [1], [1]))]);

        Assert.IsTrue(Markup(book).Single().Stale);
        Assert.IsTrue(book.All().Single().Stale);
    }
}
