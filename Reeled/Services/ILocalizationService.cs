using System;
using System.Globalization;

namespace Reeled.Services;

/// <summary>A language Reeled can show: its code and its name in the language itself.</summary>
public sealed record LanguageInfo(string Code, string NativeName);

public interface ILocalizationService
{
    string CurrentLanguage { get; }
    string EffectiveLanguage { get; }
    CultureInfo CurrentCulture { get; }
    /// <summary>How a full date with the time is written in this language.</summary>
    string DateTimeFormat { get; }

    string this[string key] { get; }
    string GetString(string key);
    string FormatPlural(string keyPrefix, int count);

    void SetLanguage(string languageCode);
    System.Collections.Generic.IReadOnlyList<LanguageInfo> AvailableLanguages { get; }
    event EventHandler? LanguageChanged;
}
