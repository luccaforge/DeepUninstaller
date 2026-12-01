using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Online;

/// <summary>
/// Transforma os caminhos "de modelo" documentados na internet (ex.: &lt;winAppData&gt;/Jogo/saves) em caminhos reais —
/// e REJEITA tudo o que não for claramente dados do usuário. Os dados da web não são confiáveis.
/// </summary>
public static class PathTemplate
{
    /// <summary>Raízes onde um jogo/programa legitimamente guarda dados do usuário.</summary>
    private static List<string> AllowedRoots(string? baseDir)
    {
        var l = new List<string>
        {
            KnownDirs.Roaming, KnownDirs.Local, KnownDirs.LocalLow, KnownDirs.Documents, KnownDirs.SavedGames,
            KnownDirs.ProgramData, KnownDirs.PublicDocuments, KnownDirs.UserProfile,
        };
        if (!string.IsNullOrEmpty(baseDir)) l.Add(baseDir);
        return l;
    }

    private static readonly HashSet<string> PersonalFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Documents", "Documentos", "Desktop", "Área de Trabalho", "Downloads", "Pictures", "Imagens", "Music", "Músicas", "Videos", "Vídeos",
        "OneDrive", "Saved Games", "Jogos salvos", "Favorites", "Favoritos", "Links", "Contacts", "Searches", "3D Objects", "AppData",
    };

    private static readonly HashSet<string> DeniedRegistryRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Policies", "Wow6432Node", "Valve", "Google", "Mozilla", "Adobe", "Apple", "Oracle", "Python", "Khronos", "Clients",
        "RegisteredApplications", "ODBC", "Intel", "NVIDIA Corporation", "AMD", "Epic Games", "GOG.com", "Ubisoft", "Electronic Arts", "Origin",
    };

    /// <summary>Expande um modelo de caminho de arquivo/pasta. Devolve null se o modelo for inseguro ou desconhecido.</summary>
    public static string? ExpandFile(string template, string? baseDir = null, string? gameDirName = null)
    {
        if (string.IsNullOrWhiteSpace(template) || template.Length > 400) return null;
        var t = template.Trim().Replace('\\', '/');
        if (t.StartsWith("//")) return null;                                   // UNC
        if (t.Split('/').Any(s => s == "..")) return null;                     // sai da pasta

        string Rep(string s, string tag, string? value) => s.Replace(tag, value ?? "\0", StringComparison.OrdinalIgnoreCase);
        t = Rep(t, "<home>", KnownDirs.UserProfile);
        t = Rep(t, "<winAppData>", KnownDirs.Roaming);
        t = Rep(t, "<winLocalAppData>", KnownDirs.Local);
        t = Rep(t, "<winLocalAppDataLow>", KnownDirs.LocalLow);
        t = Rep(t, "<winDocuments>", KnownDirs.Documents);
        t = Rep(t, "<winPublic>", Path.GetDirectoryName(KnownDirs.PublicDocuments) ?? "");
        t = Rep(t, "<winProgramData>", KnownDirs.ProgramData);
        t = Rep(t, "<osUserName>", Environment.UserName);
        t = Rep(t, "<storeUserId>", "*");
        t = Rep(t, "<base>", baseDir);
        t = Rep(t, "<game>", gameDirName);
        // <winDir>, <root>, <storeGameId> e qualquer outro marcador: não suportados → rejeita.
        if (t.Contains('<') || t.Contains('>') || t.Contains('\0')) return null;
        if (t.Contains('%') || t.Contains('|') || t.Contains('?') || t.Contains('"') || t.Contains(':') && !IsDriveColon(t)) return null;

        var full = t.Replace('/', '\\');
        if (!Path.IsPathFullyQualified(full)) return null;
        try { full = Path.GetFullPath(full).TrimEnd('\\'); } catch { return null; }

        // Tem que estar dentro de uma raiz de dados do usuário, com pelo menos um nível CONCRETO depois dela.
        var root = AllowedRoots(baseDir).Select(r => PathUtil.Normalize(r)).Where(r => r != null)
            .OrderByDescending(r => r!.Length).FirstOrDefault(r => PathUtil.IsStrictlyUnder(full, r!));
        if (root is null) return null;
        var rel = full[(root.TrimEnd('\\').Length + 1)..];
        var firstSeg = rel.Split('\\')[0];
        if (firstSeg.Length == 0 || firstSeg.Contains('*') || firstSeg.Contains('?')) return null;   // "<appdata>/*" apagaria tudo
        // Pastas pessoais conhecidas (também com o nome traduzido/redirecionado) nunca podem ser o alvo em si.
        if (root.Equals(PathUtil.Normalize(KnownDirs.UserProfile), StringComparison.OrdinalIgnoreCase))
        {
            var segCount = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;
            if (segCount == 1 && PersonalFolders.Contains(firstSeg)) return null;
            if (firstSeg.Equals("AppData", StringComparison.OrdinalIgnoreCase) && segCount < 3) return null;
        }
        // Nada de apontar para o AppData\Microsoft e afins.
        var prot = ProtectionList.CheckPath(full.Replace("*", "x"));
        if (prot.blocked || prot.reason != null) return null;
        return full;
    }

    private static bool IsDriveColon(string t) => t.Length >= 2 && char.IsLetter(t[0]) && t[1] == ':' && t.IndexOf(':', 2) < 0;

    /// <summary>Expande uma chave de registro documentada (HKEY_CURRENT_USER/SOFTWARE/Estúdio/Jogo). Só HKCU\Software e HKLM\SOFTWARE, com profundidade ≥ 2.</summary>
    public static string? ExpandRegistry(string template)
    {
        if (string.IsNullOrWhiteSpace(template) || template.Length > 300 || template.Contains('*') || template.Contains('<')) return null;
        var t = template.Trim().Replace('/', '\\').TrimEnd('\\');
        string hive, rest;
        if (t.StartsWith(@"HKEY_CURRENT_USER\SOFTWARE\", StringComparison.OrdinalIgnoreCase)) { hive = @"HKCU\Software"; rest = t[@"HKEY_CURRENT_USER\SOFTWARE\".Length..]; }
        else if (t.StartsWith(@"HKEY_LOCAL_MACHINE\SOFTWARE\", StringComparison.OrdinalIgnoreCase)) { hive = @"HKLM\SOFTWARE"; rest = t[@"HKEY_LOCAL_MACHINE\SOFTWARE\".Length..]; }
        else return null;

        var segs = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        // Wow6432Node\Estúdio\Jogo: o nó da arquitetura não conta como nível.
        int skip = segs.Length > 0 && segs[0].Equals("Wow6432Node", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (segs.Length - skip < 2) return null;
        if (DeniedRegistryRoots.Contains(segs[skip])) return null;
        var full = hive + (skip == 1 ? @"\Wow6432Node" : "") + "\\" + string.Join('\\', segs.Skip(skip));
        var prot = ProtectionList.CheckRegistry(full, false);
        return prot.blocked || prot.reason != null ? null : full;
    }

    /// <summary>Resolve curingas (*) de um caminho já validado e devolve só o que existe no disco (no máximo 40).</summary>
    public static IEnumerable<string> ResolveExisting(string path)
    {
        if (!path.Contains('*'))
        {
            if (File.Exists(path) || Directory.Exists(path)) yield return path;
            yield break;
        }
        var segs = path.Split('\\');
        var current = new List<string> { segs[0] + "\\" };
        for (int i = 1; i < segs.Length; i++)
        {
            var next = new List<string>();
            foreach (var cur in current)
            {
                if (!segs[i].Contains('*'))
                {
                    var p = Path.Combine(cur, segs[i]);
                    if (i == segs.Length - 1 ? (File.Exists(p) || Directory.Exists(p)) : Directory.Exists(p)) next.Add(p);
                    continue;
                }
                IEnumerable<string> entries;
                try
                {
                    entries = (i == segs.Length - 1
                        ? Directory.EnumerateFileSystemEntries(cur, segs[i], PathUtil.Shallow)
                        : Directory.EnumerateDirectories(cur, segs[i], PathUtil.Shallow)).Take(40).ToList();
                }
                catch { continue; }
                next.AddRange(entries);
            }
            current = next.Take(40).ToList();
            if (current.Count == 0) yield break;
        }
        foreach (var c in current) yield return c;
    }

    /// <summary>Converte "save"/"config" (tags do Ludusavi) em categoria.</summary>
    public static FindingCategory CategoryOf(IEnumerable<string> tags) =>
        tags.Contains("save", StringComparer.OrdinalIgnoreCase) ? FindingCategory.Saves : FindingCategory.UserData;
}
