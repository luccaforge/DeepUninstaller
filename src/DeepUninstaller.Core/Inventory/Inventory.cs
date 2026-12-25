using System.Text.Json;
using System.Text.RegularExpressions;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Inventory;

public static class UninstallRoots
{
    public static readonly string[] All =
    {
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall",
    };
}

public static partial class Win32Inventory
{
    [GeneratedRegex(@"^\{[0-9A-Fa-f\-]{36}\}$")]
    private static partial Regex GuidRx();

    [GeneratedRegex(@"^Steam App (\d+)$", RegexOptions.IgnoreCase)]
    internal static partial Regex SteamKeyRx();

    [GeneratedRegex(@"^Uplay Install (\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex UplayKeyRx();

    [GeneratedRegex(@"^(\d+)_is1$")]
    private static partial Regex GogKeyRx();

    public static List<InstalledApp> Load()
    {
        var list = new List<InstalledApp>();
        foreach (var root in UninstallRoots.All)
        {
            foreach (var name in RegUtil.SubKeys(root))
            {
                var path = RegUtil.Combine(root, name);
                using var k = RegUtil.Open(path);
                if (k is null) continue;
                var display = RegUtil.GetString(k, "DisplayName");
                if (string.IsNullOrWhiteSpace(display)) continue;
                if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                if (!string.IsNullOrEmpty(RegUtil.GetString(k, "ParentKeyName"))) continue;
                var rel = RegUtil.GetString(k, "ReleaseType") ?? "";
                if (rel.Contains("Update", StringComparison.OrdinalIgnoreCase) || rel.Contains("Hotfix", StringComparison.OrdinalIgnoreCase)) continue;
                var uninst = RegUtil.GetString(k, "UninstallString");
                var isMsi = k.GetValue("WindowsInstaller") is int wi && wi == 1;
                if (string.IsNullOrWhiteSpace(uninst) && !isMsi) continue;

                long? size = k.GetValue("EstimatedSize") is int kb && kb > 0 ? kb * 1024L : null;
                var app = new InstalledApp
                {
                    Id = path,
                    Name = display.Trim(),
                    Publisher = RegUtil.GetString(k, "Publisher")?.Trim(),
                    Version = RegUtil.GetString(k, "DisplayVersion"),
                    InstallLocation = PathUtil.Normalize(RegUtil.GetString(k, "InstallLocation")),
                    UninstallString = uninst,
                    QuietUninstallString = RegUtil.GetString(k, "QuietUninstallString"),
                    DisplayIcon = RegUtil.GetString(k, "DisplayIcon"),
                    IsWindowsInstaller = isMsi,
                    ProductCode = GuidRx().IsMatch(name) ? name.ToUpperInvariant() : null,
                    UninstallKeyPath = path,
                    SizeBytes = size,
                    Source = isMsi ? AppSource.Msi : AppSource.Programa,
                };

                Match m;
                if ((m = SteamKeyRx().Match(name)).Success) { app.Source = AppSource.Steam; app.StoreId = m.Groups[1].Value; }
                else if ((m = UplayKeyRx().Match(name)).Success) { app.Source = AppSource.Ubisoft; app.StoreId = m.Groups[1].Value; }
                else if ((m = GogKeyRx().Match(name)).Success && RegUtil.Exists($@"HKLM\SOFTWARE\WOW6432Node\GOG.com\Games\{m.Groups[1].Value}"))
                { app.Source = AppSource.Gog; app.StoreId = m.Groups[1].Value; }
                else if (IsEa(app)) app.Source = AppSource.Ea;

                list.Add(app);
            }
        }
        return list;
    }

    private static bool IsEa(InstalledApp a)
    {
        var u = a.UninstallString ?? "";
        return u.Contains("EA Desktop", StringComparison.OrdinalIgnoreCase)
            || u.Contains("EAInstaller", StringComparison.OrdinalIgnoreCase)
            || u.Contains(@"\Origin\", StringComparison.OrdinalIgnoreCase)
            || (a.Publisher?.StartsWith("Electronic Arts", StringComparison.OrdinalIgnoreCase) == true
                && !a.Name.StartsWith("EA app", StringComparison.OrdinalIgnoreCase));
    }
}

public static class SteamLocator
{
    public static string? SteamRoot()
    {
        var p = PathUtil.Normalize(RegUtil.GetString(@"HKCU\Software\Valve\Steam", "SteamPath"))
             ?? PathUtil.Normalize(RegUtil.GetString(@"HKLM\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"))
             ?? PathUtil.Normalize(RegUtil.GetString(@"HKLM\SOFTWARE\Valve\Steam", "InstallPath"));
        return p != null && Directory.Exists(p) ? p : null;
    }

    public static List<string> Libraries()
    {
        var result = new List<string>();
        var root = SteamRoot();
        if (root is null) return result;
        result.Add(root);
        var vdf = Vdf.TryParseFile(Path.Combine(root, "steamapps", "libraryfolders.vdf"));
        var lf = vdf?.Node("libraryfolders") ?? vdf?.Node("LibraryFolders");
        if (lf != null)
        {
            foreach (var (_, node) in lf.Children)
            {
                var p = PathUtil.Normalize(node.Get("path"));
                if (p != null) result.Add(p);
            }
            foreach (var (k, v) in lf.Values)
                if (int.TryParse(k, out _)) { var p = PathUtil.Normalize(v); if (p != null) result.Add(p); }
        }
        return result.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

public static class SteamInventory
{
    /// <summary>Redistribuíveis compartilhados por todos os jogos — nunca listar.</summary>
    public static readonly HashSet<string> SharedAppIds = new() { "228980", "1070560", "1391110", "1628350", "1493710", "2180100" };

    public static List<InstalledApp> Load()
    {
        var list = new List<InstalledApp>();
        foreach (var lib in SteamLocator.Libraries())
        {
            foreach (var acf in PathUtil.Files(Path.Combine(lib, "steamapps"), "appmanifest_*.acf"))
            {
                var st = Vdf.TryParseFile(acf)?.Node("AppState");
                if (st is null) continue;
                var appid = st.Get("appid");
                var name = st.Get("name");
                var dir = st.Get("installdir");
                if (appid is null || string.IsNullOrWhiteSpace(name) || SharedAppIds.Contains(appid)) continue;
                long.TryParse(st.Get("SizeOnDisk"), out var size);
                var install = string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(lib, "steamapps", "common", dir);
                list.Add(new InstalledApp
                {
                    Id = "steam:" + appid,
                    Name = name.Trim(),
                    Source = AppSource.Steam,
                    StoreId = appid,
                    InstallLocation = install,
                    ManifestPath = acf,
                    LibraryPath = lib,
                    SizeBytes = size > 0 ? size : null,
                    Publisher = null,
                });
            }
        }
        return list;
    }
}

public static class EpicInventory
{
    public static string ManifestsDir => Path.Combine(KnownDirs.ProgramData, @"Epic\EpicGamesLauncher\Data\Manifests");
    public static string LauncherInstalledDat => Path.Combine(KnownDirs.ProgramData, @"Epic\UnrealEngineLauncher\LauncherInstalled.dat");

    public static List<InstalledApp> Load()
    {
        var list = new List<InstalledApp>();
        foreach (var item in PathUtil.Files(ManifestsDir, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(item));
                var r = doc.RootElement;
                string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var name = S("DisplayName");
                var appName = S("AppName");
                if (string.IsNullOrWhiteSpace(name) || appName is null) continue;
                if (r.TryGetProperty("bIsApplication", out var isApp) && isApp.ValueKind == JsonValueKind.False) continue;
                long size = r.TryGetProperty("InstallSize", out var sz) && sz.TryGetInt64(out var s) ? s : 0;
                list.Add(new InstalledApp
                {
                    Id = "epic:" + appName,
                    Name = name.Trim(),
                    Source = AppSource.Epic,
                    StoreId = appName,
                    InstallLocation = PathUtil.Normalize(S("InstallLocation")),
                    ManifestPath = item,
                    SizeBytes = size > 0 ? size : null,
                    Version = S("AppVersionString"),
                });
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        return list;
    }
}

public static class InventoryService
{
    public static List<InstalledApp> LoadAll()
    {
        var win32 = Win32Inventory.Load();
        var steam = SteamInventory.Load();
        var epic = EpicInventory.Load();

        // Steam: o manifesto é a fonte oficial; a entrada "Steam App X" do registro vira só evidência extra.
        var steamById = steam.ToDictionary(s => s.StoreId!, s => s);
        foreach (var w in win32.Where(w => w.Source == AppSource.Steam).ToList())
        {
            if (steamById.TryGetValue(w.StoreId!, out var s))
            {
                s.UninstallKeyPath = w.UninstallKeyPath;
                s.Publisher ??= w.Publisher;
                s.DisplayIcon ??= w.DisplayIcon;
                win32.Remove(w);
            }
        }

        // Epic: se existir entrada Win32 com a mesma pasta, mescla.
        foreach (var e in epic)
        {
            var match = win32.FirstOrDefault(w => w.InstallLocation != null && e.InstallLocation != null
                && w.InstallLocation.Equals(e.InstallLocation, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                e.UninstallKeyPath = match.UninstallKeyPath;
                e.UninstallString = match.UninstallString;
                e.Publisher ??= match.Publisher;
                win32.Remove(match);
            }
        }

        // Duplicatas (mesmo programa em HKLM e HKCU, ou 32/64 bits).
        var dedup = win32
            .GroupBy(w => (TextNorm.Compact(w.Name), w.Version ?? "", w.InstallLocation ?? ""))
            .Select(g => g.First());

        var store = new List<InstalledApp>();
        try { store = StoreInventory.Load(); } catch (Exception ex) { Log.Warn("Não foi possível listar os apps da Microsoft Store", ex); }

        return dedup.Concat(steam).Concat(epic).Concat(store)
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
