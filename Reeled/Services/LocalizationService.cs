using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Reeled.Services;

public class LocalizationService : ILocalizationService
{
    private string _currentLanguage = "System";
    private string _effectiveLanguage = "en";
    private CultureInfo _currentCulture = CultureInfo.InvariantCulture;

    private readonly Dictionary<string, Dictionary<string, string>> _loadedDictionaries = new(StringComparer.OrdinalIgnoreCase);

    public string CurrentLanguage => _currentLanguage;
    public string EffectiveLanguage => _effectiveLanguage;
    public CultureInfo CurrentCulture => _currentCulture;

    public event EventHandler? LanguageChanged;

    public string this[string key] => GetString(key);

    public LocalizationService()
    {
        LoadJsonDictionaries();
        AvailableLanguages = _loadedDictionaries
            .Select(l => new LanguageInfo(l.Key, l.Value.GetValueOrDefault("__language_native_name", l.Key)))
            .OrderBy(l => l.Code != "en").ThenBy(l => l.NativeName, StringComparer.InvariantCultureIgnoreCase)
            .ToList();
        ApplyLanguage("System");
    }

    public void SetLanguage(string languageCode)
    {
        if (string.Equals(_currentLanguage, languageCode, StringComparison.OrdinalIgnoreCase))
            return;

        ApplyLanguage(languageCode);
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>One entry per file in Localization, named in its own language. English comes first.</summary>
    public IReadOnlyList<LanguageInfo> AvailableLanguages { get; private set; } = [];

    private void LoadJsonDictionaries()
    {
        try
        {
            var searchPaths = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "Localization"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Localization"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "Localization"),
                Path.Combine(Environment.CurrentDirectory, "Reeled", "Localization"),
                Path.Combine(Environment.CurrentDirectory, "Localization")
            };

            string? localizationDir = null;
            foreach (var p in searchPaths)
            {
                if (Directory.Exists(p))
                {
                    localizationDir = p;
                    break;
                }
            }

            if (localizationDir != null)
            {
                foreach (var file in Directory.EnumerateFiles(localizationDir, "*.json"))
                {
                    try
                    {
                        string json = File.ReadAllText(file);
                        var dict = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.DictionaryStringString);
                        if (dict != null)
                        {
                            string langCode = Path.GetFileNameWithoutExtension(file);
                            if (dict.TryGetValue("__language_code", out var code) && !string.IsNullOrWhiteSpace(code))
                            {
                                langCode = code;
                            }
                            _loadedDictionaries[langCode] = new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
                        }
                    }
                    catch (Exception ex)
                    {
                        Helpers.Log.Error($"Localization.Load Error {file}", ex);
                    }
                }
            }
        }
        catch { }
    }

    private void ApplyLanguage(string languageCode)
    {
        _currentLanguage = string.IsNullOrWhiteSpace(languageCode) ? "System" : languageCode;

        // A language whose file is gone counts as the system's
        _effectiveLanguage = AvailableLanguages.FirstOrDefault(l => string.Equals(l.Code, _currentLanguage, StringComparison.OrdinalIgnoreCase))?.Code
            ?? DetectSystemLanguage();

        try
        {
            _currentCulture = new CultureInfo(About("__culture", "en-US"));
        }
        catch
        {
            _currentCulture = CultureInfo.InvariantCulture;
        }

        try
        {
            CultureInfo.DefaultThreadCurrentCulture = _currentCulture;
            CultureInfo.DefaultThreadCurrentUICulture = _currentCulture;
            CultureInfo.CurrentCulture = _currentCulture;
            CultureInfo.CurrentUICulture = _currentCulture;
        }
        catch { }
    }

    /// <summary>The first language in the user's Windows list that Reeled has, otherwise English.</summary>
    private string DetectSystemLanguage()
    {
        var wanted = new List<string>();
        try { wanted.AddRange(Windows.System.UserProfile.GlobalizationPreferences.Languages); } catch { }
        if (wanted.Count == 0) wanted.AddRange([CultureInfo.CurrentUICulture.Name, CultureInfo.InstalledUICulture.Name]);

        foreach (var tag in wanted)
        {
            string code = tag.Split('-')[0];
            if (AvailableLanguages.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase)) is { } found) return found.Code;
        }
        return "en";
    }

    /// <summary>A "__" entry of the current language's file: facts about the language itself, never taken from English.</summary>
    private string About(string key, string fallback) =>
        _loadedDictionaries.TryGetValue(_effectiveLanguage, out var dict) && dict.TryGetValue(key, out var value) && value.Length > 0 ? value : fallback;

    public string DateTimeFormat => About("__date_time_format", "yyyy-MM-dd HH:mm");

    public string GetString(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;

        // 1. Check loaded JSON dictionary for effective language
        if (_loadedDictionaries.TryGetValue(_effectiveLanguage, out var dict) && dict.TryGetValue(key, out var val))
        {
            if (!string.IsNullOrEmpty(val)) return val;
        }

        // 2. Fallback to loaded English JSON dictionary
        if (_loadedDictionaries.TryGetValue("en", out var enDict) && enDict.TryGetValue(key, out var enVal))
        {
            if (!string.IsNullOrEmpty(enVal)) return enVal;
        }

        // 3. In-memory safety net
        if (EnglishFallback.TryGetValue(key, out var enFbVal))
            return enFbVal;

        return key;
    }

    public string FormatPlural(string keyPrefix, int count) =>
        GetString($"{keyPrefix}_{PluralForm(About("__plural_rule", "one-many"), count)}");

    /// <summary>
    /// Which form a number takes. Polish and Ukrainian agree on 2 to 4 but not on numbers ending in 1:
    /// 21 is "21 klipów" in Polish and "21 кліп" in Ukrainian.
    /// </summary>
    internal static string PluralForm(string rule, int count)
    {
        int mod10 = count % 10, mod100 = count % 100;
        bool few = mod10 is >= 2 and <= 4 && mod100 is (< 12 or > 14);
        return rule switch
        {
            "east-slavic" => mod10 == 1 && mod100 != 11 ? "One" : few ? "Few" : "Many",
            "polish" => count == 1 ? "One" : few ? "Few" : "Many",
            _ => count == 1 ? "One" : "Many"
        };
    }

    private static readonly Dictionary<string, string> EnglishFallback = new(StringComparer.OrdinalIgnoreCase)
    {
        ["App_Title"] = "Reeled",
        ["Nav_Home"] = "Home",
        ["Nav_Favorites"] = "Favorites",
        ["Nav_SavedMoments"] = "Saved Moments",
        ["Nav_Folders"] = "Folders",
        ["Nav_AddFolder"] = "Add",
        ["Nav_Settings"] = "Settings",
        ["Date_Today"] = "Today",
        ["Date_Yesterday"] = "Yesterday",
        ["Plural_Clip_One"] = "clip",
        ["Plural_Clip_Many"] = "clips",
        ["Plural_Moment_One"] = "moment",
        ["Plural_Moment_Many"] = "moments",
        ["Updates_StatusTitle"] = "Reeled is up to date",
        ["Updates_StatusAvailable"] = "Update available",
        ["Updates_StatusReady"] = "Ready to install",
        ["Common_Cancel"] = "Cancel"
    };
}
