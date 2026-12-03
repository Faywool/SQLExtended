using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json;
using Xunit;

namespace SQLExtended.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void Language_files_have_the_same_keys()
    {
        string root = FindRepoRoot();
        Dictionary<string, string> en = ReadCatalogue(Path.Combine(root, "SQLExtended", "Localization", "en.json"));
        Dictionary<string, string> zh = ReadCatalogue(Path.Combine(root, "SQLExtended", "Localization", "zh-CN.json"));

        Assert.Equal(en.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
            zh.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void No_translation_is_empty()
    {
        string root = FindRepoRoot();
        foreach (string language in new[] { "en", "zh-CN" })
        {
            Dictionary<string, string> catalogue = ReadCatalogue(Path.Combine(root, "SQLExtended", "Localization", language + ".json"));
            Assert.All(catalogue, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"{language}.json: '{pair.Key}' is empty"));
        }
    }

    [Fact]
    public void Every_xaml_localization_key_exists()
    {
        string root = FindRepoRoot();
        Dictionary<string, string> en = ReadCatalogue(Path.Combine(root, "SQLExtended", "Localization", "en.json"));
        var locReference = new Regex(@"\{loc:Loc\s+([A-Za-z0-9_]+)\s*\}", RegexOptions.Compiled);

        string[] missing = SourceRoots(root)
            .SelectMany(sourceRoot => Directory.EnumerateFiles(sourceRoot, "*.xaml", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path))
            .SelectMany(path => locReference.Matches(File.ReadAllText(path)).Cast<Match>()
                .Where(match => !en.ContainsKey(match.Groups[1].Value))
                .Select(match => $"{Path.GetFileName(path)}: {match.Groups[1].Value}"))
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void Every_code_localization_key_exists()
    {
        string root = FindRepoRoot();
        Dictionary<string, string> en = ReadCatalogue(Path.Combine(root, "SQLExtended", "Localization", "en.json"));
        var locReference = new Regex(@"Loc\.Instance(?:\.Format)?[\(\[]""([A-Za-z0-9_]+)""", RegexOptions.Compiled);

        string[] missing = SourceRoots(root)
            .SelectMany(sourceRoot => Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path))
            .SelectMany(path => locReference.Matches(File.ReadAllText(path)).Cast<Match>()
                .Where(match => !en.ContainsKey(match.Groups[1].Value))
                .Select(match => $"{Path.GetFileName(path)}: {match.Groups[1].Value}"))
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void Vsct_zh_cn_is_fully_translated()
    {
        string root = FindRepoRoot();
        XDocument en = XDocument.Load(Path.Combine(root, "SQLExtended", "SsmsSchemaViewerPackage.vsct"));
        XDocument zh = XDocument.Load(Path.Combine(root, "SQLExtended", "SsmsSchemaViewerPackage.zh-CN.vsct"));

        List<XElement> enTexts = TextElements(en);
        List<XElement> zhTexts = TextElements(zh);
        Assert.Equal(enTexts.Count, zhTexts.Count);

        var intentionallyUntranslated = new HashSet<string>(StringComparer.Ordinal)
        {
            "SQLExtended",
            "ScriptCast",
        };

        for (int i = 0; i < enTexts.Count; i++)
        {
            Assert.False(string.IsNullOrWhiteSpace(zhTexts[i].Value), $"{zhTexts[i].Name.LocalName} at index {i} is empty");
            if (!intentionallyUntranslated.Contains(enTexts[i].Value))
                Assert.NotEqual(enTexts[i].Value, zhTexts[i].Value);
        }
    }

    /// <summary>
    /// The status line, the notice bar and the message boxes take a string, so an English sentence handed
    /// straight to one of them compiles, runs, and shows in English in the Chinese interface. This is the
    /// sweep that was run by hand to finish the localisation; keeping it as a test is what stops the next
    /// feature from quietly reintroducing one.
    /// </summary>
    [Fact]
    public void No_user_visible_text_is_left_handed_in_code()
    {
        string root = FindRepoRoot();
        var shapes = new[]
        {
            new Regex(@"SetStatus(?:Bar|BarText)?\(\s*\$?""([^""\\]{4,})""", RegexOptions.Compiled),
            new Regex(@"CacheStatusBar\.SetText\(\s*\$?""([^""\\]{4,})""", RegexOptions.Compiled),
            new Regex(@"ShowNotice\(\s*\$?""([^""\\]{4,})""", RegexOptions.Compiled),
            new Regex(@"StatusText\.Text\s*=\s*\$?""([^""\\]{4,})""", RegexOptions.Compiled),
            new Regex(@"PreviewHeader\.Text\s*=\s*\$?""([^""\\]{4,})""", RegexOptions.Compiled),
            new Regex(@"MessageBox\.Show\(\s*\$?""([^""\\]{4,})""", RegexOptions.Compiled),
            new Regex(@"VsShellUtilities\.ShowMessageBox\([^;]*?\$?""([^""\\]{6,})""", RegexOptions.Compiled),

            // The second sweep: clickable text that is set in code rather than written to a status line —
            // window and control labels, and the row text the diagnostics dashboards compose.
            new Regex(@"\b(?:Text|Caption|Header|ToolTip|Title|Content|Watermark|Label|Message)\s*=\s*\$?""([^""\\]{4,})""", RegexOptions.Compiled),
            new Regex(@"\.SetText\(\s*\$?""([^""\\]{4,})""", RegexOptions.Compiled),
        };

        // Not prose: file filters, generated SQL, paths and format-only fragments.
        var notProse = new Regex(@"\.(sql|xlsx|json|md|txt|log)\b|^SELECT|^SET |^--|^\s*\{", RegexOptions.Compiled);

        // English on purpose, so the sweep cannot be "finished" by translating them: the snippet catalogue's
        // titles and its SQL-shaped descriptions are the SQL the user is inserting, and the formatter command's
        // title is the undo step's name.
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "Format With" };
        var exemptFiles = new[] { "SnippetManager.cs" };

        string[] found = SourceRoots(root)
            .SelectMany(sourceRoot => Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path) && !exemptFiles.Contains(Path.GetFileName(path)))
            .SelectMany(path =>
            {
                string text = File.ReadAllText(path);
                return shapes.SelectMany(shape => shape.Matches(text).Cast<Match>()
                    .Select(match => new { File = path, Text = match.Groups[1].Value }));
            })
            .Where(hit => !notProse.IsMatch(hit.Text) && !allowed.Contains(hit.Text) && ReadsAsProse(hit.Text))
            .Select(hit => $"{Path.GetFileName(hit.File)}: {hit.Text}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(found);
    }

    /// <summary>
    /// A custom markup extension cannot hand WPF a <c>Binding</c>: only the built-in <c>{Binding}</c> has a BAML
    /// record of its own, so the framework treats a returned Binding as a plain value, fails to assign it, and
    /// the window dies on load — the settings dialog shipped once as
    /// "Set property 'System.Windows.Window.Title' threw an exception. &lt;&lt; ArgumentException: 'Binding' is
    /// not a valid value for property 'Title'." Every <c>{loc:Loc}</c> is a load-time string now, which is why
    /// this test pins the two ways back: a Binding, or the old SetBinding-and-UnsetValue dance that installed a
    /// binding the generated BAML then cleared.
    /// </summary>
    [Fact]
    public void Loc_extension_hands_a_string_to_xaml()
    {
        string root = FindRepoRoot();
        string[] code = File.ReadAllLines(Path.Combine(root, "SQLExtended", "Localization", "LocExtension.cs"))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .ToArray();
        string source = string.Join("\n", code);

        Assert.DoesNotContain("new Binding", source, StringComparison.Ordinal);
        Assert.DoesNotContain("BindingOperations", source, StringComparison.Ordinal);
        Assert.DoesNotContain("typeof(Binding)", source, StringComparison.Ordinal);
        Assert.Contains("Loc.Instance[Key]", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>{</c> is structural in a format string, so a translation that keeps one from the English ("Copy {0} to
    /// {'folder'}") turns every call into a <c>FormatException</c> at the moment the line is shown — a crash in
    /// the middle of a dashboard refresh, on the machine whose language was translated last. Every brace has to
    /// belong to a well-formed placeholder: <c>{0}</c>, <c>{0:N0}</c>, <c>{0,-5:N0}</c>. The format specifier is
    /// left uninterpreted on purpose — the test has no idea whether argument 0 is a number, and a real
    /// <c>string.Format</c> here would fail on <c>{0:N0}</c> given a string.
    /// </summary>
    [Fact]
    public void Every_translation_has_balanced_placeholders()
    {
        string root = FindRepoRoot();
        var placeholder = new Regex(@"\{\d+(?:,[^{}]*)?(?::[^{}]*)?\}", RegexOptions.Compiled);
        var broken = new List<string>();

        foreach (string language in new[] { "en", "zh-CN" })
        {
            Dictionary<string, string> catalogue = ReadCatalogue(Path.Combine(root, "SQLExtended", "Localization", language + ".json"));
            foreach (KeyValuePair<string, string> pair in catalogue)
            {
                string remainder = placeholder.Replace(pair.Value, string.Empty);
                if (remainder.IndexOf('{') >= 0 || remainder.IndexOf('}') >= 0)
                    broken.Add($"{language}.json: '{pair.Key}' — {pair.Value}");
            }
        }

        Assert.Empty(broken);
    }

    private static bool ReadsAsProse(string text)
    {
        int words = Regex.Matches(text, "[A-Za-z]{2,}").Count;
        return words >= 2 && text.Contains(" ");
    }

    /// <summary>
    /// XAML text that is typed straight into an attribute never passes through a status line or a message box,
    /// so the code guard cannot see it: a button labelled "Import..." stays English in the Chinese interface
    /// because nothing ever asked for a key. This is the XAML half of the same sweep.
    /// </summary>
    [Fact]
    public void No_english_is_left_in_xaml_display_attributes()
    {
        string root = FindRepoRoot();
        var attribute = new Regex(@"(?:Text|Content|Header|ToolTip|Title|Watermark|Label)=""([^""]*)""", RegexOptions.Compiled);

        // Values that are not sentences: icons, bindings, font families, URLs and the SQL examples the
        // settings dialog shows on purpose.
        var notProse = new Regex(@"^\{|\{Binding|&#x|^\.\.|^[A-Z ]+$|^[a-z]{2,}-[A-Z]|^SELECT |^CREATE |^ALTER |^EXEC |^--|^https?://|^[A-Za-z0-9.]+$",
            RegexOptions.Compiled);
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "Segoe UI",
            "Segoe MDL2 Assets",
            "Segoe Fluent Icons, Segoe MDL2 Assets",
        };

        string[] found = SourceRoots(root)
            .SelectMany(sourceRoot => Directory.EnumerateFiles(sourceRoot, "*.xaml", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(path))
            .SelectMany(path => attribute.Matches(File.ReadAllText(path)).Cast<Match>()
                .Select(match => new { Path = path, Text = match.Groups[1].Value }))
            .Where(hit => hit.Text.Length > 0
                          && !notProse.IsMatch(hit.Text)
                          && !allowed.Contains(hit.Text)
                          && Regex.IsMatch(hit.Text, "[A-Za-z]{2,}[ ,]")
                          && ReadsAsProse(hit.Text))
            .Select(hit => $"{System.IO.Path.GetFileName(hit.Path)}: {hit.Text}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(found);
    }

    private static List<XElement> TextElements(XDocument document)
    {
        return document.Descendants()
            .Where(element => element.Name.LocalName is "ButtonText" or "ToolTipText")
            .ToList();
    }

    private static string[] SourceRoots(string root)
    {
        return new[]
        {
            Path.Combine(root, "SQLExtended"),
            Path.Combine(root, "SchemaCompare"),
        };
    }

    private static bool IsBuildOutput(string path)
    {
        string separator = Path.DirectorySeparatorChar.ToString();
        return path.Contains(separator + "bin" + separator, StringComparison.OrdinalIgnoreCase)
               || path.Contains(separator + "obj" + separator, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> ReadCatalogue(string path)
    {
        return JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(path))
               ?? new Dictionary<string, string>();
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "SQLExtended.slnx")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
