using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Processes;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Inventory;

/// <summary>Descobre a qual programa pertence um arquivo, atalho ou pasta (usado pelo "Desinstalar com DeepUninstaller" do botão direito).</summary>
public static class AppLocator
{
    /// <summary>O alvo de um atalho .lnk/.url; os outros caminhos voltam como estão.</summary>
    public static string ResolveShortcut(string path)
    {
        if (path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
        {
            try { return File.ReadLines(path).FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))?[4..].Trim() ?? path; }
            catch (Exception ex) { Log.Swallowed(ex); return path; }
        }
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return path;
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            var sc = shell.CreateShortcut(path);
            var target = (string)sc.TargetPath;
            // Atalhos do Squirrel (Discord, Slack...) apontam para Update.exe --processStart App.exe: a pasta é a mesma.
            if (!string.IsNullOrWhiteSpace(target)) return target;
        }
        catch (Exception ex) { Log.Swallowed(ex); }
        return ProcessBlocker.ShortcutTarget(path) ?? path;
    }

    public static InstalledApp? Find(string path, IEnumerable<InstalledApp> apps)
    {
        var target = ResolveShortcut(path.Trim().Trim('"'));
        var list = apps.ToList();
        // Atalho de loja: steam://rungameid/ID, com.epicgames.launcher://apps/ID?...
        if (target.Contains("://"))
        {
            var m = System.Text.RegularExpressions.Regex.Match(target, @"steam://\w+/(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) return list.FirstOrDefault(a => a.Source == AppSource.Steam && a.StoreId == m.Groups[1].Value);
            return list.FirstOrDefault(a => a.Source == AppSource.Epic && a.StoreId is { Length: > 4 } id && target.Contains(id, StringComparison.OrdinalIgnoreCase));
        }
        var full = PathUtil.Normalize(target);
        if (full is null) return null;

        var exact = list.FirstOrDefault(a => full.Equals(a.MainExePath, StringComparison.OrdinalIgnoreCase)
                                             || full.Equals(PathUtil.ExtractExePath(a.DisplayIcon), StringComparison.OrdinalIgnoreCase)
                                             || full.Equals(PathUtil.ExtractExePath(a.UninstallString), StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        // A pasta de instalação mais específica que contém o arquivo.
        return list.Select(a => (app: a, dir: EvidenceBuilder.ResolveInstallDirs(a).Where(d => PathUtil.IsUnderOrEqual(full, d)).OrderByDescending(d => d.Length).FirstOrDefault()))
            .Where(x => x.dir != null).OrderByDescending(x => x.dir!.Length).ThenBy(x => x.app.IsPortable).Select(x => x.app).FirstOrDefault();
    }

    private static bool HasExe(string dir)
    {
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return Directory.EnumerateFiles(dir, "*.exe", opts).Any();
        }
        catch { return false; }
    }

    /// <summary>Nenhum programa conhecido: trata o exe (ou a pasta) como programa solto, se for seguro.</summary>
    public static InstalledApp? AsLoose(string path)
    {
        var full = PathUtil.Normalize(ResolveShortcut(path.Trim().Trim('"')));
        if (full is null) return null;
        var prot = ProtectionList.CheckPath(full);
        if (prot.blocked || prot.reason != null) return null;
        if (Directory.Exists(full))
            // Uma pasta comum (documentos, fotos) não é um programa: precisa ter um executável dentro.
            return ProtectionList.IsOwnAppFolder(full) || !HasExe(full) ? null
                : new InstalledApp { Id = "loose:" + full.ToLowerInvariant(), Name = PathUtil.Leaf(full), Source = AppSource.Portatil, InstallLocation = full };
        if (!File.Exists(full) || !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        var id = ExeInfo.Read(full);
        return new InstalledApp
        {
            Id = "loose:" + full.ToLowerInvariant(), Name = id.Product ?? id.Description ?? Path.GetFileNameWithoutExtension(full),
            Source = AppSource.Portatil, Publisher = id.Company, Version = id.Version, MainExePath = full, SizeBytes = PathUtil.Size(full),
        };
    }
}
