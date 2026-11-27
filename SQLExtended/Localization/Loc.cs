using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;

namespace SQLExtended.Localization;

/// <summary>
/// Tiny JSON-backed string catalogue. One instance is shared by every window and by code-behind,
/// so a language switch updates both XAML bindings and imperative status text.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public const string English = "en";
    public const string SimplifiedChinese = "zh-CN";

    private const string ResourcePrefix = "SQLExtended.Localization.";
    private static readonly Lazy<Loc> LazyInstance = new(() => new Loc());

    private Dictionary<string, string> _current = new(StringComparer.Ordinal);
    private Dictionary<string, string> _fallback = new(StringComparer.Ordinal);

    private Loc()
    {
        LoadLanguage(ResolveInitialLanguage());
    }

    public static Loc Instance => LazyInstance.Value;

    /// <summary>The language actually loaded, either <see cref="English"/> or <see cref="SimplifiedChinese"/>.</summary>
    public string Language { get; private set; } = English;

    public event PropertyChangedEventHandler PropertyChanged;

    /// <summary>
    /// Binding path used by <see cref="LocExtension"/>. Unknown keys fall back to English and then to
    /// the key itself, which is deliberate: a missing translation shows a readable key, never blank UI.
    /// </summary>
    public string this[string key]
    {
        get
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            if (_current.TryGetValue(key, out string value)) return value;
            if (_fallback.TryGetValue(key, out value)) return value;
            return key;
        }
    }

    public string Format(string key, params object[] args)
    {
        string format = this[key];
        return args.Length == 0 ? format : string.Format(CultureInfo.CurrentCulture, format, args);
    }

    public void SetLanguage(string language)
    {
        string normalized = Normalize(language);
        if (string.Equals(Language, normalized, StringComparison.Ordinal)) return;

        LoadLanguage(normalized);
        // "Item[]" is the WPF binding path for an indexer; raising it refreshes every {loc:Loc Key}
        // binding without recreating the controls.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
    }

    private void LoadLanguage(string language)
    {
        _fallback = ReadStrings(English);
        _current = language == English ? _fallback : ReadStrings(language);
        Language = language;
    }

    private static Dictionary<string, string> ReadStrings(string language)
    {
        Assembly assembly = typeof(Loc).Assembly;
        string resourceName = ResourcePrefix + language + ".json";

        using Stream stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            string available = string.Join(", ", assembly.GetManifestResourceNames());
            throw new InvalidOperationException($"Localization resource '{resourceName}' not found. Available: {available}");
        }

        using var reader = new StreamReader(stream);
        string json = reader.ReadToEnd();
        return JsonConvert.DeserializeObject<Dictionary<string, string>>(json)
               ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static string ResolveInitialLanguage()
    {
        string forced = Environment.GetEnvironmentVariable("SQLEXTENDED_LANG");
        if (!string.IsNullOrWhiteSpace(forced)) return Normalize(forced);

        // SSMS may run with an English UI culture on a Chinese Windows install, so check all three:
        // the shell's UI culture first, then the process culture, then the OS install language.
        foreach (CultureInfo culture in new[] { CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture, CultureInfo.InstalledUICulture })
        {
            if (culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase))
                return SimplifiedChinese;
        }

        return English;
    }

    private static string Normalize(string language)
    {
        if (string.IsNullOrWhiteSpace(language)) return English;
        string trimmed = language.Trim();
        if (trimmed.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return SimplifiedChinese;
        return English;
    }
}
