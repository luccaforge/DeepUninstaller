using System.Globalization;
using System.Text.Json;

namespace DeepUninstaller.Core.Util;

/// <summary>
/// Idioma dos textos. O português fica no próprio código e serve de chave; <c>Lang/en.json</c> traz o inglês.
/// Texto sem tradução aparece em português. O idioma é escolhido uma vez, antes de qualquer janela.
/// </summary>
public static class L
{
    private static Dictionary<string, string>? _map;

    public static bool IsEnglish => _map != null;
    /// <summary>Números e datas seguem o idioma do programa.</summary>
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("pt-BR");

    public static string Date => IsEnglish ? "yyyy-MM-dd" : "dd/MM/yyyy";
    public static string DateTime => Date + " HH:mm";

    /// <param name="language">"pt", "en" ou null (o do Windows: português se for português, senão inglês).</param>
    public static void Use(string? language)
    {
        var en = (language ?? CultureInfo.InstalledUICulture.TwoLetterISOLanguageName) != "pt";
        if (language == null && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pt") en = false;
        _map = en ? LoadEnglish() : null;
        Culture = CultureInfo.GetCultureInfo(en ? "en-US" : "pt-BR");
    }

    public static Dictionary<string, string> LoadEnglish()
    {
        using var s = typeof(L).Assembly.GetManifestResourceStream("en.json");
        return s == null ? new() : JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? new();
    }

    /// <summary>Texto fixo.</summary>
    public static string T(string text) => _map != null && _map.TryGetValue(text, out var t) ? t : text;

    /// <summary>Texto com valores: a chave é o formato, com {0}, {1}… no lugar deles.</summary>
    public static string F(FormattableString text) => string.Format(Culture, T(text.Format), text.GetArguments());
}
