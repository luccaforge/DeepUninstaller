using System.IO.Compression;
using System.Text.Json;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Monitor;

public sealed class TraceItem
{
    /// <summary>Lido pelos leitores de tela.</summary>
    public override string ToString() => $"{Kind}: {Path} {ValueName}";

    public FindingKind Kind { get; set; }
    public string Path { get; set; } = "";
    public string? ValueName { get; set; }
}

public sealed class InstallTrace
{
    /// <summary>Lido pelos leitores de tela.</summary>
    public override string ToString() => $"{Name}, {CreatedLabel}";

    public string Name { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public List<TraceItem> Items { get; set; } = new();
    /// <summary>Entradas de desinstalação criadas durante a instalação (para associar ao programa).</summary>
    public List<string> UninstallKeys { get; set; } = new();
    public string? FilePath { get; set; }
    public string CreatedLabel => CreatedUtc.ToLocalTime().ToString(L.DateTime);
    public int Count => Items.Count;
}

internal sealed class Snapshot
{
    public string Name { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    /// <summary>Foto iniciada pelo vigia automático (e não pelo usuário).</summary>
    public bool Auto { get; set; }
    public HashSet<string> Dirs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Keys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Services { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Tasks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Tira uma "foto" do sistema antes e depois de instalar algo e grava a diferença.</summary>
public static class InstallMonitor
{
    private static string MonitorDir => KnownDirs.Ensure(Path.Combine(KnownDirs.DataRoot, "Monitor"));
    public static string TracesDir => KnownDirs.Ensure(Path.Combine(KnownDirs.DataRoot, "Traces"));
    private static string PendingFile => Path.Combine(MonitorDir, "pending.json.gz");

    public static bool HasPending => File.Exists(PendingFile);

    public static string? PendingName
    {
        get
        {
            try { return HasPending ? Load(PendingFile).Name : null; } catch { return null; }
        }
    }

    /// <summary>A foto pendente foi iniciada automaticamente?</summary>
    public static bool PendingAuto
    {
        get
        {
            try { return HasPending && Load(PendingFile).Auto; } catch { return false; }
        }
    }

    private static readonly string[] NoisyFragments =
    {
        @"\AppData\Local\Temp", @"\AppData\Local\Microsoft", @"\AppData\Roaming\Microsoft", @"\AppData\Local\Packages",
        @"\AppData\Local\D3DSCache", @"\AppData\Local\NVIDIA", @"\AppData\Local\CrashDumps", @"\AppData\Local\Google\Chrome",
        @"\AppData\Local\BraveSoftware", @"\Mozilla\Firefox\Profiles", @"\ProgramData\Microsoft", @"\DeepUninstaller",
        @"\AppData\Local\AMD\DxCache", @"\AppData\Local\AMD\DxcCache", @"\AppData\Local\AMD\VkCache", @"\AppData\Local\AMD\GLCache",
        @"\NVIDIA\DXCache", @"\NVIDIA\GLCache", @"\steamapps\shadercache", @"\steamapps\downloading", @"\steamapps\temp", @"\.claude",
        @"\Steam\appcache", @"\Steam\logs", @"\Steam\htmlcache", @"\Steam\depotcache", @"\AppData\Local\pip", @"\node_modules",
    };

    private static bool Noisy(string p) => NoisyFragments.Any(n => p.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<(string root, int depth)> DirRoots()
    {
        yield return (KnownDirs.Roaming, 4);
        yield return (KnownDirs.Local, 4);
        yield return (KnownDirs.LocalLow, 4);
        yield return (KnownDirs.ProgramData, 4);
        yield return (KnownDirs.Documents, 4);
        yield return (KnownDirs.SavedGames, 3);
        yield return (KnownDirs.PublicDocuments, 3);
        yield return (KnownDirs.ProgramFiles, 3);
        yield return (KnownDirs.ProgramFilesX86, 3);
        yield return (KnownDirs.StartMenuPrograms, 3);
        yield return (KnownDirs.CommonStartMenuPrograms, 3);
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            yield return (d.RootDirectory.FullName.TrimEnd('\\'), 3);
        foreach (var lib in SteamLocator.Libraries())
            yield return (Path.Combine(lib, "steamapps"), 4);
    }

    private static readonly HashSet<string> SkipAtDriveRoot = new(StringComparer.OrdinalIgnoreCase)
    { "Windows", "Users", "ProgramData", "Program Files", "Program Files (x86)", "$Recycle.Bin", "System Volume Information", "Recovery", "$WinREAgent", "DeepUninstaller.Quarantine" };

    private static Snapshot Take(string name, IProgress<string>? progress, CancellationToken ct)
    {
        var s = new Snapshot { Name = name, CreatedUtc = DateTime.UtcNow };
        foreach (var (root, depth) in DirRoots())
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            progress?.Report(L.F($"Lendo {root}..."));
            bool driveRoot = root.Length <= 3;
            WalkDirs(root, depth, s.Dirs, driveRoot, ct);
        }
        foreach (var d in new[] { KnownDirs.Desktop, KnownDirs.PublicDesktop })
            foreach (var f in PathUtil.Files(d)) s.Files.Add(f);
        foreach (var d in new[] { KnownDirs.StartMenuPrograms, KnownDirs.CommonStartMenuPrograms })
            try { foreach (var f in Directory.EnumerateFiles(d, "*.lnk", PathUtil.Deep)) s.Files.Add(f); } catch (Exception swallowed) { Log.Swallowed(swallowed); }

        progress?.Report(L.T("Lendo o registro..."));
        foreach (var root in new[] { @"HKCU\Software", @"HKLM\SOFTWARE", @"HKLM\SOFTWARE\WOW6432Node" })
            WalkKeys(root, 4, s.Keys, ct);
        foreach (var root in UninstallRoots.All) foreach (var k in RegUtil.SubKeys(root)) s.Keys.Add(RegUtil.Combine(root, k));
        foreach (var root in new[] { @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", @"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths" })
            foreach (var k in RegUtil.SubKeys(root)) s.Keys.Add(RegUtil.Combine(root, k));
        foreach (var classes in new[] { @"HKLM\SOFTWARE\Classes", @"HKCU\Software\Classes" })
        {
            foreach (var k in RegUtil.SubKeys(classes)) if (!k.StartsWith('.')) s.Keys.Add(RegUtil.Combine(classes, k));
            foreach (var k in RegUtil.SubKeys(classes + @"\CLSID")) s.Keys.Add($@"{classes}\CLSID\{k}");
        }
        foreach (var run in new[] { @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" })
        {
            using var k = RegUtil.Open(run);
            if (k is null) continue;
            foreach (var v in k.GetValueNames()) s.Values.Add(run + "|" + v);
        }
        foreach (var svc in RegUtil.SubKeys(@"HKLM\SYSTEM\CurrentControlSet\Services")) s.Services.Add(svc);
        try { foreach (var t in Directory.EnumerateFiles(KnownDirs.TasksDir, "*", PathUtil.Deep)) s.Tasks.Add(t[KnownDirs.TasksDir.Length..]); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return s;
    }

    private static void WalkDirs(string root, int depth, HashSet<string> set, bool driveRoot, CancellationToken ct)
    {
        var stack = new Stack<(string path, int level)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (p, lvl) = stack.Pop();
            if (lvl >= depth) continue;
            foreach (var d in PathUtil.Dirs(p))
            {
                if (driveRoot && lvl == 0 && SkipAtDriveRoot.Contains(PathUtil.Leaf(d))) continue;
                if (Noisy(d)) continue;
                set.Add(d);
                stack.Push((d, lvl + 1));
            }
        }
    }

    private static void WalkKeys(string root, int depth, HashSet<string> set, CancellationToken ct)
    {
        var stack = new Stack<(string path, int level)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (p, lvl) = stack.Pop();
            if (lvl >= depth) continue;
            foreach (var k in RegUtil.SubKeys(p))
            {
                if (lvl == 0 && (k.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) || k.Equals("Classes", StringComparison.OrdinalIgnoreCase)
                                 || k.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase) || k.Equals("Policies", StringComparison.OrdinalIgnoreCase))) continue;
                var full = RegUtil.Combine(p, k);
                set.Add(full);
                stack.Push((full, lvl + 1));
            }
        }
    }

    private static void Save(Snapshot s, string file)
    {
        using var fs = File.Create(file);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        JsonSerializer.Serialize(gz, s);
    }

    private static Snapshot Load(string file)
    {
        using var fs = File.OpenRead(file);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        var s = JsonSerializer.Deserialize<Snapshot>(gz)!;
        s.Dirs = new(s.Dirs, StringComparer.OrdinalIgnoreCase);
        s.Files = new(s.Files, StringComparer.OrdinalIgnoreCase);
        s.Keys = new(s.Keys, StringComparer.OrdinalIgnoreCase);
        s.Values = new(s.Values, StringComparer.OrdinalIgnoreCase);
        s.Services = new(s.Services, StringComparer.OrdinalIgnoreCase);
        s.Tasks = new(s.Tasks, StringComparer.OrdinalIgnoreCase);
        return s;
    }

    public static Task StartAsync(string name, IProgress<string>? progress = null, CancellationToken ct = default, bool auto = false) => Task.Run(() =>
    {
        var s = Take(name, progress, ct);
        s.Auto = auto;
        Save(s, PendingFile);
        progress?.Report(L.F($"Foto inicial salva ({s.Dirs.Count:N0} pastas, {s.Keys.Count:N0} chaves). Agora instale o programa."));
    }, ct);

    public static void CancelPending() { try { File.Delete(PendingFile); } catch (Exception swallowed) { Log.Swallowed(swallowed); } }

    /// <summary>Conclui a foto pendente. Se ela veio do vigia automático e nada parecido com uma instalação apareceu, devolve null e descarta.</summary>
    public static Task<InstallTrace?> FinishAsync(IProgress<string>? progress = null, CancellationToken ct = default) => Task.Run<InstallTrace?>(() =>
    {
        var before = Load(PendingFile);
        var after = Take(before.Name, progress, ct);
        progress?.Report(L.T("Comparando..."));
        var trace = new InstallTrace { Name = before.Name, CreatedUtc = DateTime.UtcNow };

        foreach (var d in TopMost(after.Dirs.Except(before.Dirs, StringComparer.OrdinalIgnoreCase)))
            trace.Items.Add(new TraceItem { Kind = FindingKind.Directory, Path = d });
        foreach (var f in after.Files.Except(before.Files, StringComparer.OrdinalIgnoreCase))
            if (!trace.Items.Any(i => PathUtil.IsStrictlyUnder(f, i.Path)))
                trace.Items.Add(new TraceItem { Kind = FindingKind.File, Path = f });
        foreach (var k in TopMost(after.Keys.Except(before.Keys, StringComparer.OrdinalIgnoreCase)))
        {
            trace.Items.Add(new TraceItem { Kind = FindingKind.RegistryKey, Path = k });
            if (UninstallRoots.All.Any(r => PathUtil.IsStrictlyUnder(k, r))) trace.UninstallKeys.Add(k);
        }
        foreach (var v in after.Values.Except(before.Values, StringComparer.OrdinalIgnoreCase))
        {
            var i = v.IndexOf('|');
            trace.Items.Add(new TraceItem { Kind = FindingKind.RegistryValue, Path = v[..i], ValueName = v[(i + 1)..] });
        }
        foreach (var s in after.Services.Except(before.Services, StringComparer.OrdinalIgnoreCase))
            trace.Items.Add(new TraceItem { Kind = FindingKind.Service, Path = s });
        foreach (var t in after.Tasks.Except(before.Tasks, StringComparer.OrdinalIgnoreCase))
            trace.Items.Add(new TraceItem { Kind = FindingKind.ScheduledTask, Path = t });

        if (before.Auto)
        {
            // Sem entrada de desinstalação e sem pasta nova: foi um instalador cancelado ou um falso alarme.
            if (trace.UninstallKeys.Count == 0 && !trace.Items.Any(i => i.Kind == FindingKind.Directory))
            {
                File.Delete(PendingFile);
                progress?.Report(L.T("Nenhuma instalação detectada; nada foi salvo."));
                return null;
            }
            // O nome do programa vem da própria entrada de desinstalação que ele criou.
            foreach (var k in trace.UninstallKeys)
            {
                var dn = RegUtil.GetString(k, "DisplayName");
                if (!string.IsNullOrWhiteSpace(dn)) { trace.Name = dn.Trim(); break; }
            }
        }

        var safe = string.Concat(trace.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        trace.FilePath = Path.Combine(TracesDir, $"{DateTime.Now:yyyyMMdd-HHmmss}_{safe}.json");
        File.WriteAllText(trace.FilePath, JsonSerializer.Serialize(trace, new JsonSerializerOptions { WriteIndented = true }));
        File.Delete(PendingFile);
        progress?.Report(L.F($"Rastro salvo: {trace.Items.Count} item(ns) novos."));
        return trace;
    }, ct);

    private static IEnumerable<string> TopMost(IEnumerable<string> items)
    {
        var sorted = items.OrderBy(x => x.Length).ToList();
        var kept = new List<string>();
        foreach (var s in sorted)
            if (!kept.Any(k => PathUtil.IsStrictlyUnder(s, k))) kept.Add(s);
        return kept;
    }

    public static List<InstallTrace> ListTraces()
    {
        var list = new List<InstallTrace>();
        foreach (var f in PathUtil.Files(TracesDir, "*.json"))
        {
            try
            {
                var t = JsonSerializer.Deserialize<InstallTrace>(File.ReadAllText(f));
                if (t != null) { t.FilePath = f; list.Add(t); }
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        return list.OrderByDescending(t => t.CreatedUtc).ToList();
    }

    public static void Delete(InstallTrace t) { if (t.FilePath != null) File.Delete(t.FilePath); }

    /// <summary>Encontra o rastro de instalação que corresponde ao programa.</summary>
    public static InstallTrace? FindFor(InstalledApp app, IEnumerable<InstallTrace> traces)
    {
        var list = traces.ToList();
        if (app.UninstallKeyPath != null)
        {
            var byKey = list.FirstOrDefault(t => t.UninstallKeys.Contains(app.UninstallKeyPath, StringComparer.OrdinalIgnoreCase));
            if (byKey != null) return byKey;
        }
        var tokens = TextNorm.NameVariants(app.Name).ToHashSet();
        return list.FirstOrDefault(t => tokens.Contains(TextNorm.Compact(t.Name)));
    }
}
