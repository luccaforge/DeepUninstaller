using System.Text.RegularExpressions;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Orphans;

/// <summary>Um programa que já foi removido e o que sobrou dele.</summary>
public sealed class OrphanResult
{
    /// <summary>Lido pelos leitores de tela.</summary>
    public override string ToString() => $"{Name}, {CountLabel}, {SizeLabel}";

    public required InstalledApp Ghost { get; init; }
    public required List<Finding> Findings { get; init; }
    public int ItemCount => Findings.Count(f => !f.IsBlocked);
    public long TotalSize => Findings.Where(f => !f.IsBlocked).Sum(f => f.SizeBytes ?? 0);
    public string SizeLabel => TotalSize > 0 ? Format.Bytes(TotalSize) : "";
    public string Name => Ghost.Name;
    public string Initial => string.IsNullOrEmpty(Ghost.Name) ? "?" : Ghost.Name.TrimStart('{', '[', '(', '.')[..1].ToUpperInvariant();
    public string CountLabel => ItemCount == 1 ? "1 item" : L.F($"{ItemCount} itens");
    /// <summary>Programas instalados agora com nome parecido — as sobras podem ser deles.</summary>
    public List<string> RelatedLive { get; init; } = new();
    public string ProofText => (RelatedLive.Count > 0 ? L.F($"⚠ Parecido com programa instalado: {string.Join(", ", RelatedLive.Take(2))}  •  ") : "")
                               + string.Join("  •  ", Ghost.GhostProofs.Distinct().Take(2));
}

/// <summary>
/// Acha sobras de programas JÁ DESINSTALADOS. Em vez de adivinhar pastas pelo nome, procura PROVAS de que algo existiu e sumiu
/// (entrada de desinstalação apontando para o nada, exe lembrado pelo Windows que não existe mais, pasta de programa só com dados)
/// e monta um "programa fantasma" com a identidade dele. Aí o mesmo motor de varredura procura as sobras.
/// </summary>
public static partial class OrphanFinder
{
    [GeneratedRegex(@"^(setup|install|installer|uninstall|update|updater|unins\d*|launcher|start|run|main|app|game|client|crashhandler|crashreporter)$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericNameRx();

    private static readonly string[] SystemPublishers = { "microsoft", "nvidia", "advanced micro devices", "amd", "intel", "realtek", "windows" };

    /// <summary>Pastas de Program Files que não são de programas de terceiros.</summary>
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Common Files", "Windows NT", "Windows Mail", "Windows Media Player", "Windows Defender", "Windows Photo Viewer", "Windows Sidebar",
        "WindowsApps", "WindowsPowerShell", "Internet Explorer", "Microsoft", "Microsoft.NET", "Reference Assemblies", "dotnet", "ModifiableWindowsApps",
        "Uninstall Information", "MSBuild", "IIS", "IIS Express", "Windows Kits", "Windows Defender Advanced Threat Protection", "Package Cache",
        "NVIDIA Corporation", "NVIDIA", "AMD", "Intel", "Realtek", "Steam", "Epic Games", "GOG Galaxy", "Ubisoft", "EA Games", "Electronic Arts", "Origin",
        "Riot Games", "Battle.net", "Common", "desktop.ini",
    };

    // ---------------- Fase 1: montar os fantasmas ----------------

    /// <summary>
    /// Entrada de desinstalação que o Windows ainda lista, mas cuja pasta/desinstalador sumiu: o programa NÃO está mais lá.
    /// (Ela aparece no inventário como "instalada", então não pode contar como programa vivo.)
    /// </summary>
    public static bool IsBrokenEntry(InstalledApp a)
    {
        if (a.Source is not (AppSource.Programa or AppSource.Msi)) return false;
        var loc = PathUtil.Normalize(a.InstallLocation);
        var ux = PathUtil.ExtractExePath(a.UninstallString);
        if (ux != null && ux.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) ux = null;
        if (loc != null) return Missing(loc);
        return ux != null && Missing(ux);
    }

    public static List<InstalledApp> FindGhosts(IReadOnlyList<InstalledApp> installed, IReadOnlyList<InstalledApp> portable, CancellationToken ct = default)
    {
        var live = installed.Where(a => !IsBrokenEntry(a)).Concat(portable).ToList();
        var liveNames = new HashSet<string>();
        foreach (var a in live) foreach (var v in TextNorm.NameVariants(a.Name)) if (v.Length >= 4) liveNames.Add(v);
        // Fabricantes de programas vivos também contam: "Riot Games" não é sobra se o VALORANT (da Riot Games) está instalado.
        foreach (var a in live) foreach (var v in TextNorm.PublisherVariants(a.Publisher)) if (v.Length >= 4) liveNames.Add(v);
        var liveExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in live)
            foreach (var e in new[] { a.MainExePath, PathUtil.ExtractExePath(a.DisplayIcon), PathUtil.ExtractExePath(a.UninstallString) })
                if (e != null) liveExes.Add(e);
        var liveDirs = live.SelectMany(a => EvidenceBuilder.ResolveInstallDirs(a)).ToList();
        var containers = Containers();

        var ghosts = new Dictionary<string, InstalledApp>();
        InstalledApp Get(string name, string? publisher)
        {
            var key = TextNorm.Compact(name);
            if (!ghosts.TryGetValue(key, out var g))
            {
                g = new InstalledApp { Id = "ghost:" + key, Name = name.Trim(), Source = AppSource.Removido, Publisher = publisher };
                ghosts[key] = g;
            }
            g.Publisher ??= publisher;
            return g;
        }
        bool Acceptable(string name)
        {
            var c = TextNorm.Compact(name);
            if (c.Length < 4 || GenericNameRx().IsMatch(name.Trim())) return false;
            if (EvidenceBuilder.GenericExe.Contains(c) || EvidenceBuilder.SharedRuntimeRx().IsMatch(name)) return false;
            // Nomes "comuns" só são recusados quando são de fato genéricos, do Windows ou de driver. Nome de fabricante/launcher
            // (ex.: "Riot Games", "Ubisoft") é aceito: a prova de que sumiu vem da entrada quebrada / pasta vazia, não do nome.
            if (NameMatcher.NeverMatch.Contains(c) && (KnownFolders.IsGenericName(c) || KnownFolders.DriverVendor(c, false) != null
                || KnownFolders.WindowsItem(name, false) != null || c.StartsWith("windows") || c.StartsWith("microsoft"))) return false;
            return !TextNorm.NameVariants(name).Any(v => liveNames.Contains(v));   // o programa voltou ou foi movido
        }

        // A) Entradas de desinstalação quebradas
        foreach (var root in UninstallRoots.All)
            foreach (var sub in RegUtil.SubKeys(root))
            {
                ct.ThrowIfCancellationRequested();
                var path = RegUtil.Combine(root, sub);
                using var k = RegUtil.Open(path);
                if (k is null) continue;
                var name = RegUtil.GetString(k, "DisplayName");
                if (string.IsNullOrWhiteSpace(name) || !Acceptable(name)) continue;
                if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                var pub = RegUtil.GetString(k, "Publisher")?.Trim();
                if (SystemPublishers.Any(p => (pub ?? "").StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                if (Win32Inventory.SteamKeyRx().IsMatch(sub)) continue;   // jogos da Steam têm outro caminho de remoção

                var loc = PathUtil.Normalize(RegUtil.GetString(k, "InstallLocation"));
                var uninstExe = PathUtil.ExtractExePath(RegUtil.GetString(k, "UninstallString"));
                if (uninstExe != null && uninstExe.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) uninstExe = null;
                var iconExe = PathUtil.ExtractExePath(RegUtil.GetString(k, "DisplayIcon"));

                string? proof = null;
                if (loc != null && Missing(loc)) proof = L.F($"A entrada de desinstalação aponta para uma pasta que não existe mais ({loc})");
                else if (loc == null && uninstExe != null && Missing(uninstExe)) proof = L.F($"O desinstalador registrado não existe mais ({uninstExe})");
                if (proof is null) continue;

                var g = Get(name, pub);
                g.Version ??= RegUtil.GetString(k, "DisplayVersion");
                g.UninstallKeyPath ??= path;
                g.UninstallString ??= RegUtil.GetString(k, "UninstallString");
                g.InstallLocation ??= loc ?? (uninstExe != null ? Path.GetDirectoryName(uninstExe) : null);
                if (Guid.TryParse(sub.Trim('{', '}'), out _)) g.ProductCode ??= sub.ToUpperInvariant();
                foreach (var e in new[] { iconExe, uninstExe }) if (e != null && !g.KnownExePaths.Contains(e)) g.KnownExePaths.Add(e);
                g.GhostProofs.Add(proof);
            }

        // B) Executáveis que o Windows lembra de ter visto rodar e que não existem mais
        foreach (var h in RunHistory.Read())
        {
            ct.ThrowIfCancellationRequested();
            var exe = h.ExePath;
            if (liveExes.Contains(exe) || !Missing(exe)) continue;
            if (PathUtil.IsUnderOrEqual(exe, KnownDirs.Temp) || exe.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase)) continue;   // instaladores
            if (PathUtil.IsUnderOrEqual(exe, KnownDirs.Windows) || exe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
                || exe.Contains(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;                   // Windows e apps da Microsoft Store (não dá para ver dentro)
            if (liveDirs.Any(d => PathUtil.IsUnderOrEqual(exe, d))) continue;                                  // pasta de programa vivo
            if (PortableInventory.LooksLikeInstaller(exe)) continue;
            if (SystemPublishers.Any(p => (h.Company ?? "").StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;

            // A PASTA do programa tem que ter sumido por inteiro, logo abaixo de uma pasta "de guardar programas".
            // (Exe sumido numa pasta que continua existindo = atualização de versão, não desinstalação.)
            var appFolder = MissingAppFolder(exe, containers);
            if (appFolder is null) continue;
            var name = PathUtil.Leaf(appFolder).Replace('_', ' ').Trim();
            var nameKey = TextNorm.Compact(name);
            // Nome de pasta que não diz nada ("Nova pasta", "publish"): usa o nome do exe.
            if (EvidenceBuilder.GenericLeaf.Contains(nameKey))
                name = Path.GetFileNameWithoutExtension(exe);
            if (!Acceptable(name)) continue;

            var g = Get(name, h.Company);
            if (!g.KnownExePaths.Contains(exe)) g.KnownExePaths.Add(exe);
            g.InstallLocation ??= appFolder;
            g.GhostProofs.Add(L.F($"O Windows lembra de ter executado {Path.GetFileName(exe)}, mas a pasta do programa não existe mais ({appFolder})"));
        }

        // C) Pastas em Program Files que só têm dados (nenhum .exe/.dll) e não pertencem a nenhum programa instalado
        foreach (var pf in new[] { KnownDirs.ProgramFiles, KnownDirs.ProgramFilesX86, KnownDirs.LocalPrograms }.Where(Directory.Exists).Distinct())
            foreach (var d in PathUtil.Dirs(pf))
            {
                ct.ThrowIfCancellationRequested();
                var leaf = PathUtil.Leaf(d);
                if (SystemFolders.Contains(leaf) || leaf.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
                    || leaf.StartsWith('.') || leaf.Contains(".tmp", StringComparison.OrdinalIgnoreCase) || leaf.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                if (liveDirs.Any(x => PathUtil.IsUnderOrEqual(x, d) || PathUtil.IsUnderOrEqual(d, x))) continue;
                var prot = ProtectionList.CheckPath(d);
                if (prot.blocked || prot.reason != null || !Acceptable(leaf)) continue;
                if (live.Any(a => TextNorm.PublisherVariants(a.Publisher).Contains(TextNorm.Compact(leaf)))) continue;   // pasta do fabricante de algo instalado
                if (!DataOnly(d)) continue;
                var g = Get(leaf, null);
                g.InstallLocation ??= d;
                g.GhostProofs.Add(L.F($"Pasta em {PathUtil.Leaf(pf)} sem nenhum programa dentro (só dados) e sem programa instalado com esse nome"));
            }

        return ghosts.Values.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    [GeneratedRegex(@"games?|jogos|repacks?|programas|programs|\bapps?\b|software|portable|ferramentas|tools", RegexOptions.IgnoreCase)]
    private static partial Regex ContainerNameRx();

    /// <summary>Pastas onde as pessoas guardam programas: o programa mora numa subpasta delas.</summary>
    internal static List<string> Containers()
    {
        var l = new List<string>();
        void A(string? p) { var n = PathUtil.Normalize(p); if (n != null && !l.Contains(n, StringComparer.OrdinalIgnoreCase)) l.Add(n); }
        A(KnownDirs.ProgramFiles); A(KnownDirs.ProgramFilesX86); A(KnownDirs.LocalPrograms); A(KnownDirs.Roaming); A(KnownDirs.Local);
        A(KnownDirs.Downloads); A(KnownDirs.Desktop); A(KnownDirs.Documents);
        foreach (var d in DriveInfo.GetDrives()) A(d.Name);
        foreach (var lib in SteamLocator.Libraries()) A(Path.Combine(lib, "steamapps", "common"));
        foreach (var f in AppSettings.Load().ExtraFolders) A(f);
        return l;
    }

    /// <summary>
    /// A pasta (inteira) do programa que sumiu: o primeiro nível que não existe logo abaixo de uma pasta que existe e é "de guardar programas".
    /// null = a pasta do exe ainda existe (atualização/limpeza parcial), o exe estava solto num contêiner ou o contêiner não é conhecido.
    /// </summary>
    internal static string? MissingAppFolder(string exe, List<string> containers)
    {
        var dir = Path.GetDirectoryName(exe);
        if (dir is null || Directory.Exists(dir)) return null;
        string child = dir;
        var parent = Path.GetDirectoryName(child);
        while (parent != null && !Directory.Exists(parent)) { child = parent; parent = Path.GetDirectoryName(child); }
        if (parent is null) return null;
        bool container = containers.Any(c => c.Equals(parent, StringComparison.OrdinalIgnoreCase)) || ContainerNameRx().IsMatch(PathUtil.Leaf(parent));
        if (!container || parent.Contains(@"\WindowsApps", StringComparison.OrdinalIgnoreCase)) return null;
        var prot = ProtectionList.CheckPath(child);
        return prot.blocked || prot.reason != null ? null : child;
    }

    /// <summary>Existia e sumiu: o caminho não existe, mas o disco está presente (disco desconectado não conta).</summary>
    internal static bool Missing(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path)) return false;
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return false;
            var di = new DriveInfo(root);
            return di.DriveType == DriveType.Fixed && di.IsReady;
        }
        catch { return false; }
    }

    /// <summary>Pasta sem nenhum executável/biblioteca (até 3 níveis): sobra de dados.</summary>
    private static bool DataOnly(string dir)
    {
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            int n = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", opts))
            {
                var ext = Path.GetExtension(f);
                if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".sys", StringComparison.OrdinalIgnoreCase)) return false;
                if (++n > 3000) return false;
            }
            return true;
        }
        catch { return false; }
    }

    // ---------------- Fase 2: procurar as sobras de cada fantasma ----------------

    /// <summary>Monta os fantasmas e varre cada um com o motor normal. Só devolve os que têm sobras de verdade.</summary>
    public static async Task<List<OrphanResult>> FindAsync(IReadOnlyList<InstalledApp> installed, IReadOnlyList<InstalledApp> portable,
        IProgress<string>? progress = null, Action<OrphanResult>? onFound = null, CancellationToken ct = default)
    {
        progress?.Report(L.T("Procurando provas de programas que já foram removidos…"));
        var ghosts = await Task.Run(() => FindGhosts(installed, portable, ct), ct);
        progress?.Report(L.F($"{ghosts.Count} candidato(s). Procurando as sobras de cada um…"));

        var all = installed.Where(a => !IsBrokenEntry(a)).Concat(portable).ToList();
        var results = new List<OrphanResult>();
        var gate = new object();
        int done = 0;
        progress?.Report(L.F($"Analisando sobras… 0/{Math.Min(ghosts.Count, 150)}  (cada programa leva alguns segundos)"));
        await Parallel.ForEachAsync(ghosts.Take(150), new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (g, token) =>
        {
            try
            {
                var ev = EvidenceBuilder.Build(g, all);
                var findings = await ScanEngine.RunAsync(ev, null, token);
                // Só interessa o que dá para remover. Itens que têm o nome de um programa instalado AGORA não são sobra
                // do que foi removido (ex.: a pasta "Bloodborne" de um Bloodborne reinstalado) — não entram na lista.
                findings = findings.Where(f => !f.IsBlocked && f.LiveOwner is null).ToList();
                if (findings.Count > 0)
                {
                    var related = ev.OtherApps.Where(o => !o.IsComponentOfTarget && o.Tokens.Overlaps(ev.NameTokens)).Select(o => o.Name).Distinct().ToList();
                    var r = new OrphanResult { Ghost = g, Findings = findings, RelatedLive = related };
                    lock (gate) results.Add(r);
                    onFound?.Invoke(r);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
            var n = Interlocked.Increment(ref done);
            progress?.Report(L.F($"Analisando sobras… {n}/{Math.Min(ghosts.Count, 150)}"));
        });
        return results.OrderByDescending(r => r.TotalSize).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}
