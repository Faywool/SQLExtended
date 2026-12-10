using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;

namespace SQLExtended.Localization;

/// <summary>
/// Tiny JSON-backed string catalogue: one instance shared by every window and by code-behind.
/// <para>
/// The language is decided once, when the first string is asked for — from <c>SQLEXTENDED_LANG</c>, then the
/// setting the package hands over through <see cref="UsePreferredLanguage"/>, then the shell's culture. XAML
/// text is baked when a window loads (<see cref="LocExtension"/> hands XAML a plain string), so a later
/// <see cref="SetLanguage"/> reaches code-behind text and windows opened afterwards, not text already on screen.
/// </para>
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public const string English = "en";
    public const string SimplifiedChinese = "zh-CN";

    private const string ResourcePrefix = "SQLExtended.Localization.";
    private static readonly Lazy<Loc> LazyInstance = new(() => new Loc());

    private static string _preferredLanguage;

    private Dictionary<string, string> _current = new(StringComparer.Ordinal);
    private Dictionary<string, string> _fallback = new(StringComparer.Ordinal);
    private Dictionary<string, string> _fromEnglish;

    private Loc()
    {
        LoadLanguage(ResolveInitialLanguage());
    }

    public static Loc Instance => LazyInstance.Value;

    /// <summary>
    /// The language the settings file asks for, or null for "decide from the shell's culture". The package
    /// calls this before any command builds a caption; calling it after the catalogue exists switches the
    /// catalogue immediately, which is what a restart would have done anyway.
    /// </summary>
    public static void UsePreferredLanguage(string language)
    {
        _preferredLanguage = string.IsNullOrWhiteSpace(language) ? null : language;
        if (LazyInstance.IsValueCreated) Instance.SetLanguage(_preferredLanguage ?? ResolveInitialLanguage());
    }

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

    /// <summary>
    /// The English text for <paramref name="key"/>, whatever <see cref="Language"/> is loaded. The toolbar
    /// localizer needs it because the shell renders a merged control's caption in its own UI language before the
    /// package can override it, so a control is matched by either spelling.
    /// </summary>
    public string EnglishText(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;
        return _fallback.TryGetValue(key, out string value) ? value : key;
    }

    /// <summary>
    /// The catalogue entry for an English sentence, for the one surface that carries its captions as text
    /// rather than as keys: the top-level menu is built in code from a table of (caption, command id) pairs,
    /// and the caption has to stay readable in that table. Anything the catalogue does not know comes back
    /// unchanged, so this can never blank a menu.
    /// </summary>
    public string FromEnglish(string english)
    {
        if (string.IsNullOrEmpty(english)) return string.Empty;

        if (_fromEnglish == null)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in _fallback)
            {
                string translated = _current.TryGetValue(pair.Key, out string value) ? value : pair.Value;
                if (!map.ContainsKey(pair.Value)) map[pair.Value] = translated;
            }
            _fromEnglish = map;
        }

        return _fromEnglish.TryGetValue(english, out string result) ? result : english;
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
        _fallback = TryReadStrings(English);
        _current = language == English ? _fallback : TryReadStrings(language);
        _fromEnglish = null;
        Language = language;
    }

    /// <summary>
    /// Never throws. The instance is a <see cref="Lazy{T}"/>, which caches a constructor's exception for good, so a
    /// catalogue that failed to load once (a stray comma in a translation) would take the main menu and every
    /// localised window down for the session. An unreadable translation falls back to English, and an unreadable
    /// English leaves every lookup returning its key.
    /// </summary>
    private static Dictionary<string, string> TryReadStrings(string language)
    {
        try
        {
            return ReadStrings(language);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] Loc: could not load the {language} catalogue: {ex}");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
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

    /// <summary>
    /// The text of <paramref name="key"/> in a named catalogue, without switching the current language. Only the
    /// command-bar localizer needs it: it has to recognise the caption the shell painted, and that one comes from
    /// the satellite table of the shell's UI culture, not from the language the setting selected.
    /// </summary>
    internal static string TextFor(string language, string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        Dictionary<string, string> strings = ReadStrings(Normalize(language));
        return strings.TryGetValue(key, out string text) ? text : null;
    }

    private static string ResolveInitialLanguage()
    {
        // The variable wins over the setting: the tests pin English with it, and a scratch run uses it to see
        // the other language without touching the settings file.
        string forced = Environment.GetEnvironmentVariable("SQLEXTENDED_LANG");
        if (!string.IsNullOrWhiteSpace(forced)) return Normalize(forced);

        if (!string.IsNullOrWhiteSpace(_preferredLanguage)) return Normalize(_preferredLanguage);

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
