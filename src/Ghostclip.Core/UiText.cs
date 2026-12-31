using System.Globalization;

namespace Ghostclip.Core;

/// <summary>Each user-facing message carries all four translations. Logs stay in English.</summary>
public static class UiText
{
    private static volatile string _code = Resolve(UiLanguage.Auto, CultureInfo.CurrentUICulture);

    public static string Code => _code;

    public static void Use(UiLanguage language) => _code = Resolve(language, CultureInfo.CurrentUICulture);

    public static string Resolve(UiLanguage language, CultureInfo windows, CultureInfo? region = null) => language switch
    {
        UiLanguage.English => "en",
        UiLanguage.Portuguese => "pt",
        UiLanguage.Spanish => "es",
        UiLanguage.Russian => "ru",
        _ when (region ?? CultureInfo.CurrentCulture).TwoLetterISOLanguageName == "ru" => "ru",
        _ => windows.TwoLetterISOLanguageName is "pt" or "es" or "ru" ? windows.TwoLetterISOLanguageName : "en",
    };

    public static UiLanguage Current => _code switch
    {
        "pt" => UiLanguage.Portuguese,
        "es" => UiLanguage.Spanish,
        "ru" => UiLanguage.Russian,
        _ => UiLanguage.English,
    };

    public static string L(string en, string pt, string es, string ru) =>
        _code switch { "pt" => pt, "es" => es, "ru" => ru, _ => en };
}
