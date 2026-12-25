using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Orphans;

public enum SignalKind { InUseNow, RunningFrom, ActiveReference, WeakReference, StaleReference, RecentlyModified, Dormant, LooksLikeProgram, CacheLike, Empty, Info }

/// <summary>Weight &lt; 0 = indício de que a pasta é USADA; weight &gt; 0 = indício de que é INÚTIL.</summary>
public sealed record UsageSignal(SignalKind Kind, string Text, int Weight);

public enum UselessCertainty { InUse, Low, Medium, High }

public sealed class UsageReport
{
    public int Score { get; init; }
    public UselessCertainty Certainty { get; init; }
    public List<UsageSignal> Signals { get; init; } = new();
    public bool InUseNow => Signals.Any(s => s.Kind is SignalKind.InUseNow or SignalKind.RunningFrom);

    public string Label => Certainty switch
    {
        UselessCertainty.High => L.T("Provavelmente inútil — certeza alta"),
        UselessCertainty.Medium => L.T("Talvez inútil — certeza média"),
        UselessCertainty.InUse => InUseNow ? L.T("EM USO agora") : L.T("Em uso por um programa"),
        _ => L.T("Não dá para garantir — certeza baixa"),
    };

    /// <summary>Os motivos mais relevantes (primeiro os que indicam USO).</summary>
    public string Summary(int max = 2) => string.Join("  •  ", Signals.Where(s => s.Kind != SignalKind.Info).OrderBy(s => s.Weight).Take(max).Select(s => s.Text));
    public string Details => string.Join(Environment.NewLine, Signals.OrderBy(s => s.Weight).Select(s => (s.Weight < 0 ? "⚠ " : s.Weight > 0 ? "✓ " : "• ") + s.Text));
}

/// <summary>Medidas de uma pasta, coletadas numa única passada.</summary>
public sealed record FolderStats(long Size, int Files, int Exes, int Dlls, DateTime NewestWriteUtc, List<string> SampleFiles, bool Truncated)
{
    public static readonly FolderStats Empty = new(0, 0, 0, 0, DateTime.MinValue, new List<string>(), false);

    public static FolderStats ForFile(string file)
    {
        try
        {
            var fi = new FileInfo(file);
            return new FolderStats(fi.Length, fi.Length > 0 ? 1 : 0, fi.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                fi.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ? 1 : 0, fi.LastWriteTimeUtc, new List<string> { file }, false);
        }
        catch { return Empty; }
    }

    public static FolderStats Walk(string dir, int maxFiles = 40000)
    {
        long size = 0; int files = 0, exes = 0, dlls = 0; var newest = DateTime.MinValue; bool truncated = false;
        var recent = new PriorityQueue<string, DateTime>();   // os 60 arquivos mais recentes
        var bins = new List<string>();
        try
        {
            var di = new DirectoryInfo(dir);
            foreach (var f in di.EnumerateFiles("*", PathUtil.Deep))
            {
                if (++files > maxFiles) { truncated = true; break; }
                try
                {
                    size += f.Length;
                    var w = f.LastWriteTimeUtc;
                    if (w > newest) newest = w;
                    var ext = f.Extension;
                    bool isExe = ext.Equals(".exe", StringComparison.OrdinalIgnoreCase), isDll = ext.Equals(".dll", StringComparison.OrdinalIgnoreCase);
                    if (isExe) exes++; else if (isDll) dlls++;
                    if ((isExe || isDll) && bins.Count < 50) bins.Add(f.FullName);
                    recent.Enqueue(f.FullName, w);
                    if (recent.Count > 60) recent.Dequeue();
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        var sample = new List<string>(bins);
        while (recent.Count > 0) { var p = recent.Dequeue(); if (!sample.Contains(p)) sample.Add(p); }
        return new FolderStats(size, Math.Min(files, maxFiles), exes, dlls, newest, sample, truncated);
    }
}

/// <summary>Quem está com arquivos de um conjunto abertos/carregados AGORA (Restart Manager do Windows) e quais programas rodam de dentro da pasta.</summary>
internal static class LiveUse
{
    // ---- Restart Manager ----
    [StructLayout(LayoutKind.Sequential)] private struct FILETIME { public uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct RM_UNIQUE_PROCESS { public int ProcessId; public FILETIME ProcessStartTime; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceShortName;
        public int ApplicationType; public uint AppStatus; public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmStartSession(out uint handle, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmRegisterResources(uint handle, uint nFiles, string[] files, uint nApps, RM_UNIQUE_PROCESS[]? apps, uint nServices, string[]? services);
    [DllImport("rstrtmgr.dll")] private static extern int RmGetList(uint handle, out uint needed, ref uint count, [In, Out] RM_PROCESS_INFO[]? info, out uint reasons);
    [DllImport("rstrtmgr.dll")] private static extern int RmEndSession(uint handle);

    /// <summary>Nomes dos programas que estão usando algum dos arquivos agora. Lista vazia = ninguém (ou o Windows não deixou ver).</summary>
    public static List<string> ProcessesUsing(IReadOnlyCollection<string> files)
    {
        var names = new List<string>();
        if (files.Count == 0) return names;
        uint session = 0;
        try
        {
            var key = new StringBuilder(33);
            if (RmStartSession(out session, 0, key) != 0) return names;
            if (RmRegisterResources(session, (uint)files.Count, files.ToArray(), 0, null, 0, null) != 0) return names;
            uint needed = 0, count = 0, reasons;
            int rc = RmGetList(session, out needed, ref count, null, out reasons);
            if (rc == 234 && needed > 0)   // ERROR_MORE_DATA
            {
                var info = new RM_PROCESS_INFO[needed + 4];
                count = (uint)info.Length;
                rc = RmGetList(session, out needed, ref count, info, out reasons);
                if (rc == 0)
                    for (int i = 0; i < count; i++)
                    {
                        var n = string.IsNullOrWhiteSpace(info[i].AppName) ? info[i].ServiceShortName : info[i].AppName;
                        if (info[i].Process.ProcessId == Environment.ProcessId) continue;   // o próprio DeepUninstaller não conta
                        if (!string.IsNullOrWhiteSpace(n) && !names.Contains(n)) names.Add(n);
                    }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        finally { if (session != 0) { try { RmEndSession(session); } catch (Exception swallowed) { Log.Swallowed(swallowed); } } }
        return names;
    }

    /// <summary>Linha de comando de cada processo em execução (revela, por exemplo, um servidor MCP rodando de dentro de uma pasta).</summary>
    public static List<(string name, string cmd)> RunningCommandLines()
    {
        var list = new List<(string, string)>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT ProcessId, Name, CommandLine FROM Win32_Process");
            foreach (System.Management.ManagementBaseObject o in searcher.Get())
            {
                try
                {
                    if (o["ProcessId"] is uint pid && pid == (uint)Environment.ProcessId) continue;
                    var cmd = o["CommandLine"] as string;
                    if (!string.IsNullOrWhiteSpace(cmd)) list.Add(((o["Name"] as string) ?? "?", cmd));
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                finally { o.Dispose(); }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return list;
    }

    // ---- Programas em execução ----
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

    /// <summary>Caminho do executável de cada processo em execução (os que o Windows deixa ler).</summary>
    public static List<string> RunningImages()
    {
        var list = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == Environment.ProcessId) continue;
                var h = OpenProcess(0x1000, false, p.Id);   // PROCESS_QUERY_LIMITED_INFORMATION
                if (h == IntPtr.Zero) continue;
                try
                {
                    var sb = new StringBuilder(1024); int size = sb.Capacity;
                    if (QueryFullProcessImageName(h, 0, sb, ref size)) list.Add(sb.ToString());
                }
                finally { CloseHandle(h); }
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
            finally { p.Dispose(); }
        }
        return list;
    }
}

/// <summary>
/// Índice de TUDO no sistema que aponta para algum caminho: Run/Inicialização, serviços, tarefas agendadas, atalhos, COM, tipos de arquivo,
/// App Paths, variáveis de ambiente (PATH), entradas de programas instalados e menções soltas no registro.
/// </summary>
public sealed class ReferenceIndex
{
    /// <param name="Owner">Quem aponta (programa, atalho, serviço, tarefa, processo, fabricante no registro) — usado para dizer DE QUEM é a pasta.</param>
    public sealed record Ref(string Source, string Target, bool Strong, bool TargetExists, string? Owner = null);

    private readonly Dictionary<string, List<Ref>> _byAncestor = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _exists = new(StringComparer.OrdinalIgnoreCase);
    public int Count { get; private set; }


    private static readonly Regex PathPattern = new(@"[A-Za-z]:\\[^""|<>*?\r\n;]*", RegexOptions.Compiled);
    private static readonly Regex ArgCut = new(@"\s+[-/]\S", RegexOptions.Compiled);

    private bool Exists(string p)
    {
        if (_exists.TryGetValue(p, out var e)) return e;
        bool r; try { r = File.Exists(p) || Directory.Exists(p); } catch { r = false; }
        _exists[p] = r;
        return r;
    }

    /// <summary>Extrai caminhos de um texto (linha de comando, valor do registro, XML) e registra cada um.</summary>
    public void AddText(string? text, string source, bool strong, int maxLen = 4000, string? owner = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > maxLen) return;
        string t;
        try { t = UserContext.ExpandForUser(text).Replace('/', '\\'); } catch { return; }
        foreach (Match m in PathPattern.Matches(t))
        {
            var raw = m.Value.TrimEnd(' ', ',', '.', '\'');
            var cut = ArgCut.Match(raw); if (cut.Success) raw = raw[..cut.Index];
            var exe = raw.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); if (exe > 0) raw = raw[..(exe + 4)];
            raw = raw.Trim().TrimEnd('\\');
            if (raw.Length < 4) continue;
            var p = PathUtil.Normalize(raw);
            if (p is null) continue;
            Add(p, source, strong, owner);
        }
    }

    private void Add(string target, string source, bool strong, string? owner = null)
    {
        Count++;
        var r = new Ref(source, target, strong, Exists(target), string.IsNullOrWhiteSpace(owner) ? null : owner.Trim());
        var p = target;
        for (int i = 0; i < 12 && p is { Length: > 3 }; i++)
        {
            if (!_byAncestor.TryGetValue(p, out var list)) _byAncestor[p] = list = new List<Ref>();
            if (list.Count < 12) list.Add(r);
            p = Path.GetDirectoryName(p);
        }
    }

    /// <summary>Referências cujo alvo está DENTRO (ou é) da pasta.</summary>
    public IReadOnlyList<Ref> Find(string folder) =>
        _byAncestor.TryGetValue(folder.TrimEnd('\\'), out var l) ? l : Array.Empty<Ref>();

    // ---------------- Montagem ----------------

    private static readonly string[] HistoricalKeyParts =
    {
        @"\MuiCache", @"\AppCompatFlags", @"\RecentDocs", @"\UserAssist", @"\ComDlg32", @"\FeatureUsage", @"\Compatibility Assistant",
        @"\SharedDLLs", @"\Installer\Folders", @"\Explorer\FileExts", @"\Search\RecentApps", @"\BagMRU", @"\Bags\", @"\Shell\MuiCache",
        @"\Windows Error Reporting", @"\Diagnostics", @"\Telemetry", @"\Notifications", @"\Uninstall\",
    };

    public static ReferenceIndex Build(IReadOnlyList<InstalledApp> live, IProgress<string>? progress = null, CancellationToken ct = default,
        ConfigIndex? cfg = null, IReadOnlyList<(string name, string cmd)>? cmdLines = null)
    {
        var ix = new ReferenceIndex();

        progress?.Report(L.T("Lendo programas instalados…"));
        foreach (var a in live)
            foreach (var d in EvidenceBuilder.ResolveInstallDirs(a)) ix.Add(d, L.F($"Programa instalado: {a.Name}"), strong: true, owner: a.Name);

        progress?.Report(L.T("Lendo inicialização, serviços e tarefas agendadas…"));
        foreach (var (key, _, label) in Scanners.RegistryScanner.ValueRoots.Where(v => v.key.Contains(@"\Run")))
        {
            using var k = RegUtil.Open(key);
            foreach (var n in SafeNames(k)) ix.AddText(ValueText(k, n), L.F($"Inicialização automática ({n})"), true, owner: n);
        }
        foreach (var root in new[] { @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths", @"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths" })
            foreach (var sub in RegUtil.SubKeys(root))
            {
                using var k = RegUtil.Open(RegUtil.Combine(root, sub));
                var appName = Path.GetFileNameWithoutExtension(sub);
                ix.AddText(RegUtil.GetString(k, null), L.F($"Atalho de execução ({sub})"), true, owner: appName);
                ix.AddText(RegUtil.GetString(k, "Path"), L.F($"Atalho de execução ({sub})"), true, owner: appName);
            }
        const string svcRoot = @"HKLM\SYSTEM\CurrentControlSet\Services";
        foreach (var svc in RegUtil.SubKeys(svcRoot))
        {
            ct.ThrowIfCancellationRequested();
            using var k = RegUtil.Open(RegUtil.Combine(svcRoot, svc));
            var display = RegUtil.GetString(k, "DisplayName");
            if (display is { Length: > 0 } && display.StartsWith('@')) display = null;   // texto de recurso (@arquivo.dll,-123): usa o nome curto
            ix.AddText(RegUtil.GetString(k, "ImagePath"), L.F($"Serviço do Windows ({svc})"), true, owner: display ?? svc);
        }
        try
        {
            foreach (var f in Directory.EnumerateFiles(KnownDirs.TasksDir, "*", PathUtil.Deep))
            {
                if (f.Contains(@"\Tasks\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
                try { ix.AddText(File.ReadAllText(f), L.F($"Tarefa agendada ({Path.GetFileName(f)})"), true, owner: Path.GetFileName(f)); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }

        progress?.Report(L.T("Lendo atalhos e variáveis de ambiente…"));
        ReadShortcuts(ix, ct);
        foreach (var scope in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            try
            {
                var vars = Environment.GetEnvironmentVariables(scope);
                foreach (System.Collections.DictionaryEntry de in vars)
                    foreach (var part in (de.Value?.ToString() ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
                        ix.AddText(part, L.F($"Variável de ambiente {de.Key}"), true);
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }

        progress?.Report(L.T("Lendo componentes e tipos de arquivo registrados…"));
        foreach (var classes in new[] { @"HKLM\SOFTWARE\Classes", @"HKCU\Software\Classes", @"HKLM\SOFTWARE\WOW6432Node\Classes" })
        {
            ct.ThrowIfCancellationRequested();
            foreach (var clsid in RegUtil.SubKeys(classes + @"\CLSID"))
            {
                var p = $@"{classes}\CLSID\{clsid}";
                ix.AddText(RegUtil.GetString(p + @"\InprocServer32", null), L.T("Componente COM registrado"), true);
                ix.AddText(RegUtil.GetString(p + @"\LocalServer32", null), L.T("Componente COM registrado"), true);
            }
            foreach (var prog in RegUtil.SubKeys(classes))
            {
                if (prog.StartsWith('.') || prog is "CLSID" or "TypeLib" or "Interface" or "AppID" or "Installer" or "WOW6432Node") continue;
                ix.AddText(RegUtil.GetString($@"{classes}\{prog}\shell\open\command", null), L.F($"Tipo de arquivo/protocolo ({prog})"), true);
            }
        }

        // Configurações das ferramentas (servidores MCP do Claude, .gitconfig…) e programas em execução com seus argumentos.
        if (cfg != null) foreach (var t in cfg.Texts) ix.AddText(t.Text, L.T("Configuração: ") + t.Source, t.Strong, maxLen: 3_000_000);
        if (cmdLines != null) foreach (var (name, cmd) in cmdLines) ix.AddText(cmd, L.F($"Em execução: {name}"), strong: true, maxLen: 20_000, owner: Path.GetFileNameWithoutExtension(name));

        progress?.Report(L.T("Procurando menções no registro (pode levar alguns segundos)…"));
        int budget = 600_000;   // limite de chaves visitadas, para nunca travar
        foreach (var root in new[] { @"HKCU\Software", @"HKLM\SOFTWARE" })
            Walk(ix, root, 0, ref budget, ct);

        return ix;
    }

    private static void Walk(ReferenceIndex ix, string path, int depth, ref int budget, CancellationToken ct)
    {
        if (budget <= 0 || depth > 7) return;
        budget--;
        if ((budget & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
        foreach (var part in HistoricalKeyParts) if (path.Contains(part, StringComparison.OrdinalIgnoreCase)) return;
        if (depth == 1 && (path.EndsWith(@"\Classes", StringComparison.OrdinalIgnoreCase) || path.EndsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase))) return;   // já tratados / só do Windows
        using var k = RegUtil.Open(path);
        if (k is null) return;
        try
        {
            foreach (var n in k.GetValueNames())
            {
                var kind = k.GetValueKind(n);
                if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString or RegistryValueKind.MultiString)) continue;
                var text = k.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch { string s => s, string[] arr => string.Join(";", arr), _ => null };
                if (text is not null && text.Length >= 4 && (text.Contains(@":\") || text.Contains('%'))) ix.AddText(text, L.F($"Citada no registro ({Shorten(path)})"), strong: false, owner: VendorOfKey(path));
            }
            foreach (var sub in k.GetSubKeyNames()) Walk(ix, path + "\\" + sub, depth + 1, ref budget, ct);
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }

    /// <summary>Dono de uma chave do registro: o primeiro nível abaixo de Software (ex.: HKCU\Software\Riot Games\… → "Riot Games").</summary>
    internal static string? VendorOfKey(string key)
    {
        var parts = key.Split('\\');
        int i = Array.FindIndex(parts, p => p.Equals("Software", StringComparison.OrdinalIgnoreCase));
        if (i < 0) return null;
        i++;
        if (i < parts.Length && parts[i].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)) i++;
        if (i >= parts.Length) return null;
        var v = parts[i];
        return v.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) || v.Equals("Classes", StringComparison.OrdinalIgnoreCase)
            || v.Equals("Policies", StringComparison.OrdinalIgnoreCase) || v.Equals("RegisteredApplications", StringComparison.OrdinalIgnoreCase) ? null : v;
    }

    private static string Shorten(string key) => key.Length <= 60 ? key : "…" + key[^57..];

    private static string[] SafeNames(RegistryKey? k) { try { return k?.GetValueNames() ?? Array.Empty<string>(); } catch { return Array.Empty<string>(); } }
    private static string? ValueText(RegistryKey? k, string name) { try { return k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString(); } catch { return null; } }

    private static void ReadShortcuts(ReferenceIndex ix, CancellationToken ct)
    {
        dynamic? shell = null;
        try { shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        if (shell is null) return;
        var dirs = new[] { KnownDirs.StartMenuPrograms, KnownDirs.CommonStartMenuPrograms, KnownDirs.Desktop, KnownDirs.PublicDesktop, KnownDirs.TaskbarPins,
                           Path.Combine(KnownDirs.Roaming, @"Microsoft\Windows\Start Menu\Programs\Startup") };
        foreach (var d in dirs.Where(Directory.Exists).Distinct())
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(d, "*.lnk", PathUtil.Deep).ToList(); } catch { continue; }
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                try { var sc = shell.CreateShortcut(f); ix.AddText((string)sc.TargetPath + " " + (string)sc.Arguments, L.F($"Atalho ({Path.GetFileNameWithoutExtension(f)})"), true, owner: Path.GetFileNameWithoutExtension(f)); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            }
        }
    }
}

/// <summary>Junta as provas de uso de uma pasta e calcula o quanto ela parece inútil.</summary>
public sealed class UsageAnalyzer
{
    public static List<string> RunningImagesNow() => LiveUse.RunningImages();

    private readonly ReferenceIndex _refs;
    private readonly List<string> _running;
    private readonly DateTime _now;

    public UsageAnalyzer(ReferenceIndex refs, List<string> runningImages, DateTime? now = null)
    {
        _refs = refs; _running = runningImages; _now = now ?? DateTime.UtcNow;
    }

    private static readonly Regex PersonalExt = new(@"^\.(docx?|xlsx?|pptx?|pdf|odt|ods|txt|md|rtf|jpe?g|png|gif|bmp|webp|heic|psd|mp3|wav|flac|mp4|mkv|avi|mov|zip|rar|7z|iso|epub|csv)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CacheName = new(@"^(cache|caches|code ?cache|gpucache|temp|tmp|logs?|crash(es|dumps?|pad)?|dumps?|webcache|shadercache|d3dscache|blob_storage|session storage)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public UsageReport Analyze(FolderEntry e, FolderStats stats)
    {
        var sig = new List<UsageSignal>();
        int score = e.Assoc switch { FolderAssoc.Unknown => 50, FolderAssoc.Removed => 65, FolderAssoc.Likely => 25, FolderAssoc.Installed => 5, _ => 0 };
        bool hardUse = false;

        // 1) Em uso AGORA
        var users = LiveUse.ProcessesUsing(stats.SampleFiles);
        if (users.Count > 0) { sig.Add(new(SignalKind.InUseNow, L.F($"Aberta agora por: {string.Join(", ", users.Take(4))}"), -100)); hardUse = true; }
        var runner = _running.FirstOrDefault(r => PathUtil.IsUnderOrEqual(r, e.Path));
        if (runner != null) { sig.Add(new(SignalKind.RunningFrom, L.F($"Um programa em execução roda daqui: {Path.GetFileName(runner)}"), -100)); hardUse = true; }

        // 2) O que no sistema aponta para a pasta
        var refs = _refs.Find(e.Path);
        var strong = refs.Where(r => r.Strong && r.TargetExists).ToList();
        var weak = refs.Where(r => !r.Strong && r.TargetExists).ToList();
        var stale = refs.Where(r => !r.TargetExists).ToList();
        if (strong.Count > 0)
        {
            sig.Add(new(SignalKind.ActiveReference, L.F($"Usada por: {string.Join("; ", strong.Select(r => r.Source).Distinct().Take(3))}"), -50));
            hardUse = true;
        }
        else if (weak.Count > 0) sig.Add(new(SignalKind.WeakReference, L.F($"Citada no registro por programas ({weak.Select(r => r.Source).Distinct().Count()} lugar(es))"), -15));
        if (stale.Count > 0 && strong.Count == 0 && weak.Count == 0)
            sig.Add(new(SignalKind.StaleReference, L.T("O que apontava para cá já não existe mais (referências quebradas)"), +10));
        if (refs.Count == 0) sig.Add(new(SignalKind.Info, L.T("Nada no sistema (inicialização, serviços, tarefas, atalhos, registro) aponta para esta pasta"), +10));

        // 3) Quando foi mexida
        if (stats.Files == 0) sig.Add(new(SignalKind.Empty, e.IsFile ? L.T("Arquivo vazio") : L.T("Pasta vazia"), +30));
        else
        {
            var days = (_now - stats.NewestWriteUtc).TotalDays;
            if (days < 7) sig.Add(new(SignalKind.RecentlyModified, L.F($"Arquivos modificados há {Math.Max(0, (int)days)} dia(s) — provavelmente em uso"), -35));
            else if (days < 30) sig.Add(new(SignalKind.RecentlyModified, L.F($"Arquivos modificados há {(int)days} dias"), -20));
            else if (days < 90) sig.Add(new(SignalKind.RecentlyModified, L.F($"Arquivos modificados há {(int)days} dias"), -8));
            else if (days >= 365) sig.Add(new(SignalKind.Dormant, L.F($"Nada modificado há {(int)(days / 365)} ano(s) ou mais"), +20));
            else if (days >= 180) sig.Add(new(SignalKind.Dormant, L.F($"Nada modificado há {(int)days} dias"), +12));
            else sig.Add(new(SignalKind.Info, L.F($"Último arquivo modificado há {(int)days} dias"), 0));
        }

        // 4) O que tem dentro
        if (stats.Exes > 0 && refs.All(r => r.TargetExists) && e.Assoc != FolderAssoc.Removed)
            sig.Add(new(SignalKind.LooksLikeProgram, L.F($"Contém {stats.Exes} programa(s) (.exe) — parece uma instalação"), -10));
        if (CacheName.IsMatch(e.Name) || LooksLikeCache(e.Path)) sig.Add(new(SignalKind.CacheLike, L.T("Parece cache/arquivos temporários (o programa recria sozinho)"), +8));

        // Arquivo pessoal (documento, foto, vídeo, compactado…): nunca "certeza alta" — só você sabe se ainda serve.
        bool personal = (e.IsFile && PersonalExt.IsMatch(Path.GetExtension(e.Path))) || e.IsUserContent;
        if (personal) sig.Add(new(SignalKind.Info, e.IsUserContent ? L.T("Parecem ser arquivos seus (projeto/repositório) — confira você mesmo")
                                                                   : L.T("Parece um arquivo pessoal (documento, mídia ou compactado) — confira você mesmo"), -40));

        score += sig.Sum(s => s.Weight);
        score = Math.Clamp(score, 0, 100);
        var certainty = hardUse ? UselessCertainty.InUse
            : e.Assoc is FolderAssoc.Installed or FolderAssoc.System ? UselessCertainty.Low
            : personal ? UselessCertainty.Low
            : score >= 75 ? UselessCertainty.High
            : score >= 50 ? UselessCertainty.Medium
            : UselessCertainty.Low;
        return new UsageReport { Score = score, Certainty = certainty, Signals = sig };
    }

    private static bool LooksLikeCache(string dir)
    {
        var subs = PathUtil.Dirs(dir).Select(PathUtil.Leaf).ToList();
        return subs.Count >= 2 && subs.Count(s => CacheName.IsMatch(s)) * 10 >= subs.Count * 7;
    }

    /// <summary>Checagem rápida, para refazer logo antes de remover: alguém está usando esta pasta AGORA?</summary>
    public static List<string> InUseRightNow(string folder, List<string>? runningImages = null)
    {
        var reasons = new List<string>();
        try
        {
            var stats = File.Exists(folder) ? FolderStats.ForFile(folder) : FolderStats.Walk(folder, 5000);
            var users = LiveUse.ProcessesUsing(stats.SampleFiles);
            if (users.Count > 0) reasons.Add(L.F($"{Path.GetFileName(folder)}: aberta agora por {string.Join(", ", users.Take(3))}"));
            var runner = (runningImages ?? LiveUse.RunningImages()).FirstOrDefault(r => PathUtil.IsUnderOrEqual(r, folder));
            if (runner != null) reasons.Add(L.F($"{Path.GetFileName(folder)}: um programa em execução roda daqui ({Path.GetFileName(runner)})"));
            else if ((DateTime.UtcNow - stats.NewestWriteUtc).TotalMinutes < 30 && stats.Files > 0)
                reasons.Add(L.F($"{Path.GetFileName(folder)}: arquivos modificados nos últimos 30 minutos"));
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return reasons;
    }
}
