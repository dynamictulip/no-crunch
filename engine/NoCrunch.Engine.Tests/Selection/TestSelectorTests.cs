using NoCrunch.Engine.Coverage;
using NoCrunch.Engine.Selection;

namespace NoCrunch.Engine.Tests.Selection;

[TestClass]
public class TestSelectorTests
{
    private const string F = "src/F.cs";
    private const string P1 = "src/P1.cs";
    private const string P2 = "src/P2.cs";

    private static string Text(int lines = 25) => string.Join("\n", Enumerable.Range(1, lines).Select(i => $"l{i}")) + "\n";

    private static string Replace(string text, int line, string with)
    {
        var lines = text.Split('\n');
        lines[line - 1] = with;
        return string.Join("\n", lines);
    }

    private static string InsertAfter(string text, int line, string add)
    {
        var lines = text.Split('\n').ToList();
        lines.Insert(line, add);
        return string.Join("\n", lines);
    }

    private static ClassCoverage Hits(string testClass, params string[] production) =>
        new(testClass, new Dictionary<string, IReadOnlySet<int>>(), production.ToHashSet());

    /// <summary>Ns.A is lines 3-10 of F.cs, Ns.B 12-20, Ns.C 22-25 (no test hits it); Ns.P is lines 3-6 of both P1.cs and P2.cs.</summary>
    private static TestProjectPass Pass(string? text = null) => new(
        "tests/T.csproj",
        [Hits("TA", "Ns.A"), Hits("TB", "Ns.B"), Hits("TAB", "Ns.A", "Ns.B"), Hits("TP", "Ns.P")],
        new Dictionary<string, IReadOnlySet<int>>
        {
            // Lines 4 and 14 are declarations with no executable code (a constant, say).
            [F] = Enumerable.Range(3, 8).Concat(Enumerable.Range(12, 9)).Concat(Enumerable.Range(22, 4)).Where(l => l is not (4 or 14)).ToHashSet(),
            [P1] = Enumerable.Range(3, 4).ToHashSet(),
            [P2] = Enumerable.Range(3, 4).ToHashSet(),
        },
        new Dictionary<string, IReadOnlySet<int>>(), new HashSet<string>(),
        new Dictionary<string, string> { [F] = ContentHash.Of(text ?? Text()), [P1] = ContentHash.Of(Text()), [P2] = ContentHash.Of(Text()) },
        new HashSet<string> { "src/Prod.csproj" },
        ClassRanges: new Dictionary<string, IReadOnlyList<ClassRange>>
        {
            [F] = [new ClassRange("Ns.A", 3, 10), new ClassRange("Ns.B", 12, 20), new ClassRange("Ns.C", 22, 25)],
            [P1] = [new ClassRange("Ns.P", 3, 6)],
            [P2] = [new ClassRange("Ns.P", 3, 6)],
        });

    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private static TestSelection Select(TestProjectPass? pass, FileEdit[] edits, string[]? edited = null, string[]? failing = null,
        Func<string, string?>? currentHash = null) =>
        TestSelector.Select(pass, edits, (edited ?? []).ToHashSet(), (failing ?? []).ToHashSet(),
            currentHash ?? (f => pass?.FileHashes.GetValueOrDefault(f)));

    private static FileEdit EditF(string newText, string? oldText = null) => new(F, oldText ?? Text(), newText);

    private static void AssertClasses(TestSelection selection, params string[] expected)
    {
        var classes = (selection as TestSelection.Classes)?.TestClasses ?? throw new AssertFailedException($"Expected classes, got {selection}");
        CollectionAssert.AreEquivalent(expected, classes.ToArray());
    }

    private static void AssertWhole(TestSelection selection, string reasonContains) =>
        StringAssert.Contains((selection as TestSelection.Whole)?.Reason ?? throw new AssertFailedException($"Expected whole project, got {selection}"), reasonContains);

    [TestMethod]
    public void Edit_inside_one_class_selects_tests_hitting_that_class() =>
        AssertClasses(Select(Pass(), [EditF(Replace(Text(), 5, "changed"))]), "TA", "TAB");

    [TestMethod]
    public void Edit_inside_another_class_selects_its_tests() =>
        AssertClasses(Select(Pass(), [EditF(Replace(Text(), 15, "changed"))]), "TB", "TAB");

    [TestMethod]
    public void Using_line_edit_touches_no_executable_code_so_is_whole() =>
        AssertWhole(Select(Pass(), [EditF(Replace(Text(), 1, "changed"))]), "executable");

    [TestMethod]
    public void A_constant_edit_inside_a_class_is_whole_because_callers_that_never_run_the_class_are_affected() =>
        AssertWhole(Select(Pass(), [EditF(Replace(Text(), 4, "changed"))]), "executable");

    [TestMethod]
    public void A_comment_only_edit_is_not_treated_as_a_code_change()
    {
        var old = Replace(Text(), 1, "// header");

        AssertClasses(Select(Pass(old), [EditF(Replace(old, 1, "// header v2"), oldText: old)]), "TA", "TB", "TAB");
    }

    [TestMethod]
    public void Insert_outside_any_class_selects_file_level() =>
        AssertClasses(Select(Pass(), [EditF(InsertAfter(Text(), 10, "field"))]), "TA", "TB", "TAB");

    [TestMethod]
    public void Edit_spanning_two_classes_selects_both() =>
        AssertClasses(Select(Pass(), [EditF(Replace(Replace(Text(), 9, "x"), 13, "y"))]), "TA", "TB", "TAB");

    [TestMethod]
    public void Partial_class_edit_in_either_file_selects_tests_hitting_the_class() =>
        AssertClasses(Select(Pass(), [new FileEdit(P2, Text(), Replace(Text(), 4, "changed"))]), "TP");

    [TestMethod]
    public void No_pass_is_whole() =>
        AssertWhole(Select(null, [EditF(Replace(Text(), 5, "x"))]), "no coverage");

    [TestMethod]
    public void Stale_pass_is_whole() =>
        AssertWhole(Select(Pass() with { Stale = true }, [EditF(Replace(Text(), 5, "x"))]), "stale");

    [TestMethod]
    public void Pass_without_class_data_is_whole() =>
        AssertWhole(Select(Pass() with { ClassRanges = null }, [EditF(Replace(Text(), 5, "x"))]), "class data");

    [TestMethod]
    public void Hash_mismatch_on_an_unedited_file_is_whole() =>
        AssertWhole(Select(Pass(), [EditF(Replace(Text(), 5, "x"))], currentHash: f => f == P1 ? "other" : Pass().FileHashes[f]), "out of date");

    [TestMethod]
    public void Previous_text_not_matching_the_pass_is_whole() =>
        AssertWhole(Select(Pass(), [EditF(Replace(Text(), 5, "x"), oldText: Replace(Text(), 2, "something else"))]), "previous text");

    [TestMethod]
    public void New_file_is_whole() =>
        AssertWhole(Select(Pass(), [new FileEdit("src/New.cs", null, Text())]), "new file");

    [TestMethod]
    public void Non_cs_file_is_whole() =>
        AssertWhole(Select(Pass(), [new FileEdit("src/Prod.csproj", "<a/>", "<b/>")]), "not C#");

    [TestMethod]
    public void File_never_in_ranges_is_whole() =>
        AssertWhole(Select(Pass(), [new FileEdit("src/Other.cs", Text(), Replace(Text(), 5, "x"))]), "never covered");

    [TestMethod]
    public void No_test_hitting_the_edited_class_is_whole() =>
        AssertWhole(Select(Pass(), [EditF(Replace(Text(), 23, "x"))]), "no test class hit");

    [TestMethod]
    public void Failing_and_edited_test_classes_are_unioned() =>
        AssertClasses(Select(Pass(), [EditF(Replace(Text(), 5, "x"))], edited: ["TY"], failing: ["TX"]), "TA", "TAB", "TX", "TY");

    [TestMethod]
    public void Only_edited_test_classes_select_just_those() =>
        AssertClasses(Select(Pass(), [], edited: ["TY"]), "TY");

    [TestMethod]
    public void Nothing_to_select_is_whole_never_an_empty_set() =>
        AssertWhole(Select(Pass(), []), "nothing");
}
