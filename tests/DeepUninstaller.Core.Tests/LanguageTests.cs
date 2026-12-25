using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Tests;

/// <summary>Texto novo sem tradução, ou tradução que perdeu um {0}, tem que aparecer aqui, e não na tela de quem usa em inglês.</summary>
public class LanguageTests
{
    private static readonly Dictionary<string, string> En = L.LoadEnglish();
    private static string Src([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src");
    private static IEnumerable<string> Files(string ext) => Directory.GetFiles(Src(), ext, SearchOption.AllDirectories)
        .Where(f => !Regex.IsMatch(f, @"[\\/](obj|bin)[\\/]"));

    [Fact]
    public void EnglishKeepsEveryPlaceholder()
    {
        Assert.True(En.Count > 1000);
        static string Args(string s) => string.Join(",", Regex.Matches(s, @"(?<!\{)\{(\d+)").Select(m => m.Groups[1].Value).Distinct().Order());
        Assert.Empty(En.Where(p => p.Value.Length == 0 || Args(p.Key) != Args(p.Value)).Select(p => p.Key));
    }

    [Fact]
    public void EveryFixedTextHasEnglish()
    {
        var missing = new List<string>();
        foreach (var f in Files("*.cs"))
            foreach (Match m in Regex.Matches(File.ReadAllText(f), @"\bL\.T\(""((?:[^""\\]|\\.)*)""\)"))
                if (!En.ContainsKey(Regex.Unescape(m.Groups[1].Value))) missing.Add($"{Path.GetFileName(f)}: {m.Groups[1].Value}");
        foreach (var f in Files("*.xaml"))
            foreach (Match m in Regex.Matches(File.ReadAllText(f), @"\{c:T '((?:[^'\\]|\\.)*)'\}"))
                if (!En.ContainsKey(WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1")))) missing.Add($"{Path.GetFileName(f)}: {m.Groups[1].Value}");
        Assert.Empty(missing);
    }

    /// <summary>Texto em português escrito direto na tela, sem passar pela tradução.</summary>
    [Fact]
    public void NoBarePortugueseInTheScreens()
    {
        var bare = Files("*.xaml").SelectMany(f => Regex.Matches(File.ReadAllText(f), @"(?:Text|Content|ToolTip|Title|Hint|Name)=""([^""{]*[à-úÀ-Ú][^""]*)""")
            .Select(m => m.Groups[1].Value)).Where(t => t != "Português");
        Assert.Empty(bare);
    }

    [Fact]
    public void PortugueseIsTheDefault()
    {
        Assert.False(L.IsEnglish);
        Assert.Equal("Cancelar", L.T("Cancelar"));
        Assert.Equal("Removendo X", L.F($"Removendo {"X"}"));
    }
}
