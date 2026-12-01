using NoCrunch.Engine.Coverage;

namespace NoCrunch.Engine.Tests.Coverage;

[TestClass]
public class CoberturaParserTests
{
    private static string Report(string sources, string classes) =>
        $"<?xml version=\"1.0\"?><coverage><sources>{sources}</sources><packages><package><classes>{classes}</classes></package></packages></coverage>";

    private static string Class(string file, params (int line, int hits)[] lines) =>
        $"<class filename=\"{file}\"><lines>{string.Join("", lines.Select(l => $"<line number=\"{l.line}\" hits=\"{l.hits}\"/>"))}</lines></class>";

    [TestMethod]
    public void Hit_lines_are_those_with_hits_above_zero()
    {
        var xml = Report("", Class("/m/A.cs", (1, 0), (2, 5), (3, 0)) + Class("/m/A.cs", (3, 3), (4, 0)));

        var map = CoberturaParser.Parse(xml);

        var a = map["/m/A.cs"];
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4 }, a.Executable.ToArray());
        CollectionAssert.AreEquivalent(new[] { 2, 3 }, a.Hit.ToArray());
    }

    [TestMethod]
    public void Relative_filenames_resolve_against_the_first_source()
    {
        var xml = Report("<source>/m/src</source><source>/other</source>", Class("Sub/B.cs", (1, 1)));

        var map = CoberturaParser.Parse(xml);

        CollectionAssert.AreEqual(new[] { "/m/src/Sub/B.cs" }, map.Keys.ToArray());
    }

    [TestMethod]
    public void Empty_report_gives_empty_map()
    {
        Assert.AreEqual(0, CoberturaParser.Parse(Report("", "")).Count);
        Assert.AreEqual(0, CoberturaParser.Parse("").Count);
    }

    private static string Named(string name, string file, params (int line, int hits)[] lines) =>
        $"<class name=\"{System.Security.SecurityElement.Escape(name)}\" filename=\"{file}\"><lines>{string.Join("", lines.Select(l => $"<line number=\"{l.line}\" hits=\"{l.hits}\"/>"))}</lines></class>";

    [TestMethod]
    [DataRow("N.Outer/<>c__DisplayClass0_0", "N.Outer")]
    [DataRow("N.Outer/<M>d__1", "N.Outer")]
    [DataRow("N.Outer/Inner", "N.Outer")]
    [DataRow("N.Outer", "N.Outer")]
    public void TopLevelType_rolls_nested_and_generated_classes_up(string name, string expected) =>
        Assert.AreEqual(expected, CoberturaParser.TopLevelType(name));

    [TestMethod]
    public void ParseClasses_returns_one_entry_per_class_and_file()
    {
        var xml = Report("",
            Named("N.A", "/m/A.cs", (1, 1), (2, 0)) + Named("N.A/<M>d__1", "/m/A.cs", (3, 4)) + Named("N.B", "/m/B.cs", (1, 0)));

        var classes = CoberturaParser.ParseClasses(xml);

        Assert.AreEqual(2, classes.Count);
        var a = classes.Single(c => c.Class == "N.A");
        Assert.AreEqual("/m/A.cs", a.File);
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3 }, a.Executable.ToArray());
        CollectionAssert.AreEquivalent(new[] { 1, 3 }, a.Hit.ToArray());
        Assert.AreEqual("/m/B.cs", classes.Single(c => c.Class == "N.B").File);
    }

    [TestMethod]
    public void A_leading_byte_order_mark_is_tolerated()
    {
        var xml = "\uFEFF" + Report("", Class("/m/A.cs", (1, 1)));

        Assert.AreEqual(1, CoberturaParser.Parse(xml).Count);
    }
}
