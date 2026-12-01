using NoCrunch.Engine.Selection;

namespace NoCrunch.Engine.Tests.Selection;

[TestClass]
public class LineDiffTests
{
    private static string Text(params string[] lines) => string.Join("\n", lines) + "\n";

    private static string Eight(Func<int, string?> change)
    {
        var lines = new List<string>();
        for (var i = 1; i <= 8; i++)
            if (change(i) is { } text) lines.Add(text);
        return Text(lines.ToArray());
    }

    private static LineSpan[] Spans(string oldText, string newText) => LineDiff.ChangedOldSpans(oldText, newText).ToArray();

    [TestMethod]
    public void Identical_text_has_no_spans() =>
        Assert.AreEqual(0, Spans(Eight(i => $"l{i}"), Eight(i => $"l{i}")).Length);

    [TestMethod]
    public void A_changed_line_gives_its_span() =>
        CollectionAssert.AreEqual(new[] { new LineSpan(3, 3) }, Spans(Eight(i => $"l{i}"), Eight(i => i == 3 ? "changed" : $"l{i}")));

    [TestMethod]
    public void Inserted_lines_give_the_gap_span() =>
        CollectionAssert.AreEqual(new[] { new LineSpan(5, 6) }, Spans(Eight(i => $"l{i}"), Text("l1", "l2", "l3", "l4", "l5", "new", "l6", "l7", "l8")));

    [TestMethod]
    public void Deleted_lines_give_their_old_span() =>
        CollectionAssert.AreEqual(new[] { new LineSpan(3, 4) }, Spans(Eight(i => $"l{i}"), Eight(i => i is 3 or 4 ? null : $"l{i}")));

    [TestMethod]
    public void Insert_at_the_start_and_at_the_end()
    {
        CollectionAssert.AreEqual(new[] { new LineSpan(0, 1) }, Spans(Text("a", "b"), Text("new", "a", "b")));
        CollectionAssert.AreEqual(new[] { new LineSpan(2, 3) }, Spans(Text("a", "b"), Text("a", "b", "new")));
    }

    [TestMethod]
    public void Crlf_versus_lf_is_no_change() =>
        Assert.AreEqual(0, Spans("a\r\nb\r\n", "a\nb\n").Length);

    [TestMethod]
    public void Two_separate_edits_give_two_spans() =>
        CollectionAssert.AreEqual(new[] { new LineSpan(2, 2), new LineSpan(7, 7) },
            Spans(Eight(i => $"l{i}"), Eight(i => i is 2 or 7 ? "x" : $"l{i}")));
}
