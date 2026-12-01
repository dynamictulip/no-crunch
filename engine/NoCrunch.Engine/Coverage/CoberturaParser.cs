using System.Xml.Linq;

namespace NoCrunch.Engine.Coverage;

/// <summary>The executable lines of a source file and the ones that were hit (1-based; <see cref="Hit"/> is a subset).</summary>
public sealed record LineSet(IReadOnlySet<int> Executable, IReadOnlySet<int> Hit);

/// <summary>What one production class (nested and generated classes rolled up into it) has in one source file.</summary>
internal sealed record ClassLines(string Class, string File, IReadOnlySet<int> Executable, IReadOnlySet<int> Hit);

/// <summary>Reads a cobertura report (as written by <c>dotnet-coverage merge -f cobertura</c>) into line sets per file.</summary>
internal static class CoberturaParser
{
    /// <summary>Keyed by absolute file path as the report names it; relative names resolve against the first source.</summary>
    public static IReadOnlyDictionary<string, LineSet> Parse(string coberturaXml)
    {
        var result = new Dictionary<string, (HashSet<int> Executable, HashSet<int> Hit)>(StringComparer.Ordinal);
        foreach (var c in ParseClasses(coberturaXml))
        {
            if (!result.TryGetValue(c.File, out var sets)) result[c.File] = sets = ([], []);
            sets.Executable.UnionWith(c.Executable);
            sets.Hit.UnionWith(c.Hit);
        }
        return result.ToDictionary(kv => kv.Key, kv => new LineSet(kv.Value.Executable, kv.Value.Hit), StringComparer.Ordinal);
    }

    /// <summary>
    /// One entry per (top-level class, file), with the class's executable and hit lines. Nested and compiler-generated
    /// classes count towards their top-level class. File names resolve like <see cref="Parse"/>.
    /// </summary>
    public static IReadOnlyList<ClassLines> ParseClasses(string coberturaXml)
    {
        if (string.IsNullOrWhiteSpace(coberturaXml.TrimStart('\uFEFF'))) return [];
        var doc = XDocument.Parse(coberturaXml.TrimStart('\uFEFF'));
        var source = doc.Descendants("source").Select(s => s.Value).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        var result = new Dictionary<(string Class, string File), (HashSet<int> Executable, HashSet<int> Hit)>();
        foreach (var cls in doc.Descendants("class"))
        {
            var file = (string?)cls.Attribute("filename");
            if (string.IsNullOrEmpty(file)) continue;
            if (!Path.IsPathRooted(file) && source is not null) file = Path.Combine(source, file);
            var key = (TopLevelType((string?)cls.Attribute("name") ?? ""), file);
            if (!result.TryGetValue(key, out var sets)) result[key] = sets = ([], []);
            foreach (var line in cls.Descendants("line"))
            {
                if (!int.TryParse((string?)line.Attribute("number"), out var number)) continue;
                sets.Executable.Add(number);
                if (int.TryParse((string?)line.Attribute("hits"), out var hits) && hits > 0) sets.Hit.Add(number);
            }
        }
        return result.Select(kv => new ClassLines(kv.Key.Class, kv.Key.File, kv.Value.Executable, kv.Value.Hit)).ToList();
    }

    /// <summary>"N.Outer/Inner" and "N.Outer/&lt;M&gt;d__1" give "N.Outer".</summary>
    public static string TopLevelType(string coberturaClassName)
    {
        var slash = coberturaClassName.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? coberturaClassName : coberturaClassName[..slash];
    }
}
