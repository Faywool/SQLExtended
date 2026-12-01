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
