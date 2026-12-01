using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Inventory;

public sealed record ExeIdentity(string? Product, string? Company, string? Description, string? Version);

/// <summary>Nome, fabricante e versão gravados dentro do próprio .exe.</summary>
public static class ExeInfo
{
    public static ExeIdentity Read(string exe)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exe);
            return new(Clean(v.ProductName), Clean(v.CompanyName), Clean(v.FileDescription), Clean(v.ProductVersion) ?? Clean(v.FileVersion));
        }
        catch { return new(null, null, null, null); }
    }

    private static string? Clean(string? s)
    {
        s = s?.Replace("\0", "").Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }
}

/// <summary>Um executável que o Windows lembra de ter visto rodar.</summary>
public sealed record RunEntry(string ExePath, string? FriendlyName, string? Company, string Source);

/// <summary>Histórico de execução do Windows: MUICache, UserAssist e Compatibility Assistant.</summary>
public static class RunHistory
{
    private const string MuiKey = @"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
    private const string AssistKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";
    private const string CompatKey = @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";

    public static List<RunEntry> Read()
    {
        var map = new Dictionary<string, RunEntry>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, string? friendly, string? company, string source)
        {
            var p = PathUtil.Normalize(path);
            if (p is null || !p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
            if (map.TryGetValue(p, out var cur))
                map[p] = cur with { FriendlyName = cur.FriendlyName ?? friendly, Company = cur.Company ?? company };
            else map[p] = new RunEntry(p, friendly, company, source);
        }

        // MUICache: "C:\x\foo.exe.FriendlyAppName" = "Foo", "C:\x\foo.exe.ApplicationCompany" = "Fabricante"
        using (var k = RegUtil.Open(MuiKey))
        {
            foreach (var n in Names(k))
            {
                var data = RegUtil.GetString(k, n);
                if (n.EndsWith(".FriendlyAppName", StringComparison.OrdinalIgnoreCase)) Add(n[..^".FriendlyAppName".Length], data, null, "MUICache");
                else if (n.EndsWith(".ApplicationCompany", StringComparison.OrdinalIgnoreCase)) Add(n[..^".ApplicationCompany".Length], null, data, "MUICache");
                else if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) Add(n, data, null, "MUICache");
            }
        }

        // UserAssist: o nome do valor é o caminho em ROT13
        foreach (var guid in RegUtil.SubKeys(AssistKey))
        {
            using var k = RegUtil.Open($@"{AssistKey}\{guid}\Count");
            foreach (var n in Names(k)) Add(Rot13(n), null, null, "UserAssist");
        }

        // Compatibility Assistant: o nome do valor é o caminho do exe
        using (var k = RegUtil.Open(CompatKey))
            foreach (var n in Names(k)) Add(n, null, null, "Compat");

        return map.Values.ToList();
    }

    private static string[] Names(Microsoft.Win32.RegistryKey? k)
    {
        try { return k?.GetValueNames() ?? Array.Empty<string>(); } catch { return Array.Empty<string>(); }
    }

    internal static string Rot13(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is >= 'a' and <= 'z') sb.Append((char)('a' + (c - 'a' + 13) % 26));
            else if (c is >= 'A' and <= 'Z') sb.Append((char)('A' + (c - 'A' + 13) % 26));
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Programas "soltos": pastas ou .exe baixados da internet, sem entrada de desinstalação.
/// Duas fontes: varredura de pastas comuns e histórico de execução do Windows.
/// </summary>
public static partial class PortableInventory
{
    [GeneratedRegex(@"setup|install|instal|redist|uninstall|updater?\b", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerNameRx();

    [GeneratedRegex(@"setup|installer|instalador|instala[cç][aã]o|install", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerDescRx();

    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".svn", ".vs", ".idea", "obj", "__pycache__", "venv", ".venv", "$recycle.bin", "system volume information",
        "windows", "program files", "program files (x86)", "programdata", "users", "recovery", "perflogs", "documents and settings",
        "deepuninstaller.quarantine", "msocache", "$windows.~bt", "$windows.~ws", "windows.old", "onedrivetemp",
    };

    private static readonly string[] BinSubdirs = { "bin", "bin64", "bin32", "binaries", "win64", "x64", "app", "game", "release", "program" };
    private static readonly string[] DevMarkers = { ".git", ".sln", "package.json", "CMakeLists.txt", "Cargo.toml", "pom.xml", "go.mod" };

    private sealed record Candidate(string? Dir, string MainExe);
    private sealed record Root(string Path, int Depth, bool FirstSegment);

    public static bool LooksLikeInstaller(string exePath)
    {
        var name = Path.GetFileNameWithoutExtension(exePath);
        return InstallerNameRx().IsMatch(name) || EvidenceBuilder.GenericExe.Contains(TextNorm.Compact(name));
    }

    public static List<InstalledApp> Load(IReadOnlyList<InstalledApp> installed, IEnumerable<string>? extraFolders = null, CancellationToken ct = default)
    {
        // Pastas e exes que já pertencem a um programa instalado.
        var installedDirs = new List<string>();
        var installedExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in installed)
        {
            installedDirs.AddRange(EvidenceBuilder.ResolveInstallDirs(a));
            var loc = PathUtil.Normalize(a.InstallLocation);
            if (loc != null) installedDirs.Add(loc);
            foreach (var e in new[] { PathUtil.ExtractExePath(a.DisplayIcon), PathUtil.ExtractExePath(a.UninstallString) })
                if (e != null) installedExes.Add(e);
        }
        bool InsideInstalled(string path) => installedDirs.Any(d => PathUtil.IsUnderOrEqual(path, d));
        bool ContainsInstalled(string path) => installedDirs.Any(d => PathUtil.IsStrictlyUnder(d, path));

        var roots = BuildRoots(extraFolders);
        var found = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        int visited = 0;

        void Walk(string dir, int depth, int maxDepth)
        {
            foreach (var sub in PathUtil.Dirs(dir))
            {
                ct.ThrowIfCancellationRequested();
                if (++visited > 40000) return;
                if (SkipDirs.Contains(PathUtil.Leaf(sub))) continue;
                var prot = ProtectionList.CheckPath(sub);
                if (prot.blocked || prot.reason != null) continue;
                if (InsideInstalled(sub)) continue;
                if (ContainsInstalled(sub)) { if (depth + 1 < maxDepth) Walk(sub, depth + 1, maxDepth); continue; }
                var cand = Inspect(sub, peekSub: depth + 1 >= maxDepth, out var stop);
                if (cand != null) { found[sub] = cand; continue; }
                if (stop) continue;
                if (depth + 1 < maxDepth) Walk(sub, depth + 1, maxDepth);
            }
        }
        foreach (var r in roots) Walk(r.Path, 0, r.Depth);

        // Histórico de execução: programas que já rodaram, mesmo fora das pastas acima.
        var history = RunHistory.Read();
        var executed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in history)
        {
            ct.ThrowIfCancellationRequested();
            executed.Add(h.ExePath);
            if (!File.Exists(h.ExePath) || installedExes.Contains(h.ExePath)) continue;
            if (InsideInstalled(h.ExePath) || IsSystemLocation(h.ExePath) || LooksLikeInstaller(h.ExePath)) continue;
            var cand = FromExe(h.ExePath, roots);
            if (cand is null) continue;
            var key = cand.Dir ?? cand.MainExe;
            if (cand.Dir != null)
            {
                var prot = ProtectionList.CheckPath(cand.Dir);
                if (prot.blocked || prot.reason != null || InsideInstalled(cand.Dir) || ContainsInstalled(cand.Dir) || SkipDirs.Contains(PathUtil.Leaf(cand.Dir))) continue;
                if (IsDevProject(cand.Dir)) continue;
            }
            found.TryAdd(key, cand);
        }

        // Executável solto direto numa pasta de downloads/desktop só conta se já foi executado (senão é só um arquivo baixado).
        var liveNames = new HashSet<string>();
        foreach (var a in installed) foreach (var v in TextNorm.NameVariants(a.Name)) if (v.Length >= 4) liveNames.Add(v);
        var result = new List<InstalledApp>();
        foreach (var (key, c) in found)
        {
            if (c.Dir is null && !executed.Contains(c.MainExe)) continue;
            var app = Make(c);
            // Um .exe solto cujo nome é o de um programa já instalado costuma ser o instalador dele, não um programa solto.
            if (c.Dir is null && TextNorm.NameVariants(app.Name).Any(liveNames.Contains)) continue;
            result.Add(app);
        }

        Parallel.ForEach(result, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            a => a.SizeBytes = a.InstallLocation != null ? PathUtil.Size(a.InstallLocation) : PathUtil.Size(a.MainExePath!));
        return result.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static List<Root> BuildRoots(IEnumerable<string>? extra)
    {
        var roots = new List<Root>();
        void R(string? p, int depth, bool first)
        {
            var n = PathUtil.Normalize(p);
            if (n is null || !Directory.Exists(n) || roots.Any(r => r.Path.Equals(n, StringComparison.OrdinalIgnoreCase))) return;
            roots.Add(new Root(n, depth, first));
        }
        R(KnownDirs.Downloads, 2, true);
        R(KnownDirs.Desktop, 2, true);
        R(KnownDirs.PublicDesktop, 1, true);
        R(KnownDirs.Documents, 2, true);
        foreach (var f in extra ?? Array.Empty<string>()) R(f, 3, true);
        foreach (var d in DriveInfo.GetDrives())
        {
            try { if (d.DriveType == DriveType.Fixed && d.IsReady) R(d.RootDirectory.FullName, 2, false); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        return roots;
    }

    private static bool IsSystemLocation(string path)
    {
        foreach (var root in new[] { KnownDirs.Windows, KnownDirs.ProgramFiles, KnownDirs.ProgramFilesX86, KnownDirs.ProgramData,
                                     Path.Combine(KnownDirs.UserProfile, "AppData"), KnownDirs.Temp })
            if (!string.IsNullOrEmpty(root) && PathUtil.IsUnderOrEqual(path, root)) return true;
        var steam = SteamLocator.SteamRoot();
        if (steam != null && PathUtil.IsUnderOrEqual(path, steam)) return true;
        return SteamLocator.Libraries().Any(l => PathUtil.IsUnderOrEqual(path, l));
    }

    private static bool IsDevProject(string dir)
    {
        foreach (var m in DevMarkers)
        {
            try
            {
                if (m.StartsWith('.') && m != ".sln") { if (Directory.Exists(Path.Combine(dir, m)) || File.Exists(Path.Combine(dir, m))) return true; }
                else if (m == ".sln") { if (Directory.EnumerateFiles(dir, "*.sln", PathUtil.Shallow).Any()) return true; }
                else if (File.Exists(Path.Combine(dir, m))) return true;
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        var n = dir.Replace('/', '\\');
        return n.Contains(@"\bin\Debug", StringComparison.OrdinalIgnoreCase) || n.Contains(@"\bin\Release", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Esta pasta é um programa? Devolve o exe principal; <paramref name="stop"/> = não vale a pena descer mais.</summary>
    private static Candidate? Inspect(string dir, bool peekSub, out bool stop)
    {
        stop = false;
        if (IsDevProject(dir)) { stop = true; return null; }

        var exes = PathUtil.Files(dir, "*.exe").ToList();
        // Sem exe na pasta: olha as subpastas típicas (bin, Binaries...) — assim "Jogo\bin\jogo.exe" resulta em "Jogo", não em "bin".
        if (exes.Count == 0)
            foreach (var sd in BinSubdirs)
            {
                var p = Path.Combine(dir, sd);
                if (Directory.Exists(p)) exes.AddRange(PathUtil.Files(p, "*.exe"));
            }
        if (exes.Count == 0) return null;

        var usable = exes.Where(e => !LooksLikeInstaller(e) && !EvidenceBuilder.SharedRuntimeRx().IsMatch(Path.GetFileName(e))
                                     && !Path.GetFileName(e).StartsWith("unins", StringComparison.OrdinalIgnoreCase)).ToList();
        if (usable.Count == 0) { stop = true; return null; }   // só instaladores
        stop = true;
        return new Candidate(dir, PickMain(dir, usable));
    }

    private static string PickMain(string dir, List<string> exes)
    {
        var leaf = TextNorm.Compact(PathUtil.Leaf(dir));
        var byName = exes.FirstOrDefault(e => leaf.Length >= 3 && TextNorm.Compact(Path.GetFileNameWithoutExtension(e)) is { Length: >= 3 } n && (n.Contains(leaf) || leaf.Contains(n)));
        if (byName != null) return byName;
        return exes.OrderByDescending(e => { try { return new FileInfo(e).Length; } catch { return 0L; } }).First();
    }

    /// <summary>Descobre a "pasta do programa" de um exe encontrado no histórico.</summary>
    private static Candidate? FromExe(string exe, List<Root> roots)
    {
        var dir = Path.GetDirectoryName(exe);
        if (dir is null) return null;
        foreach (var r in roots.OrderByDescending(r => r.Path.Length))
        {
            if (!PathUtil.IsUnderOrEqual(exe, r.Path)) continue;
            if (r.FirstSegment)
            {
                if (dir.Equals(r.Path, StringComparison.OrdinalIgnoreCase)) return new Candidate(null, exe);
                var rel = exe[(r.Path.TrimEnd('\\').Length + 1)..];
                var first = rel.Split('\\')[0];
                return new Candidate(Path.Combine(r.Path, first), exe);
            }
            if (dir.Equals(r.Path, StringComparison.OrdinalIgnoreCase)) return new Candidate(null, exe);
            break;
        }
        // Fora das pastas conhecidas: usa a pasta do exe, subindo se o nome for genérico (bin, x64...).
        var d = dir;
        for (int i = 0; i < 3; i++)
        {
            var leaf = TextNorm.Compact(PathUtil.Leaf(d));
            if (!EvidenceBuilder.GenericLeaf.Contains(leaf)) break;
            var parent = Path.GetDirectoryName(d);
            if (parent is null || parent.Length <= 3) break;
            d = parent;
        }
        // Jogos da Unreal: Jogo\Projeto\Binaries\Win64\x.exe — a pasta do jogo é a que tem "Engine" ao lado do projeto.
        var up = Path.GetDirectoryName(d);
        if (up is { Length: > 3 } && Directory.Exists(Path.Combine(up, "Engine")) && !d.Equals(dir, StringComparison.OrdinalIgnoreCase)) d = up;
        return d.Length <= 3 ? new Candidate(null, exe) : new Candidate(d, exe);
    }

    private static InstalledApp Make(Candidate c)
    {
        var id = ExeInfo.Read(c.MainExe);
        var folder = c.Dir != null ? PathUtil.Leaf(c.Dir) : Path.GetFileNameWithoutExtension(c.MainExe);
        return new InstalledApp
        {
            Id = "portable:" + (c.Dir ?? c.MainExe),
            Name = PickName(id, folder),
            Source = AppSource.Portatil,
            Publisher = id.Company,
            Version = id.Version,
            InstallLocation = c.Dir,
            MainExePath = c.MainExe,
            DisplayIcon = c.MainExe,
        };
    }

    internal static string PickName(ExeIdentity id, string folderName)
    {
        var folder = folderName.Replace('_', ' ').Trim();
        bool Usable(string? s)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length < 3 || s.Length > 48) return false;
            var c = TextNorm.Compact(s);
            return c.Length >= 3 && !EvidenceBuilder.GenericExe.Contains(c) && !EvidenceBuilder.GenericWords.Contains(c)
                   && !s.Contains("Operating System", StringComparison.OrdinalIgnoreCase);
        }
        if (Usable(id.Product)) return id.Product!;
        if (Usable(id.Description) && !InstallerDescRx().IsMatch(id.Description!)) return id.Description!;
        return folder.Length > 0 ? folder : folderName;
    }
}
