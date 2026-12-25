using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Orphans;

public enum FolderAssoc
{
    /// <summary>Pertence a um programa/ferramenta instalado (nome, fabricante, executável ou ferramenta conhecida).</summary>
    Installed,
    /// <summary>Parece pertencer a um programa instalado (só parte do nome bate, ou é citada numa configuração).</summary>
    Likely,
    /// <summary>Sobra de um programa/ferramenta que já foi removido.</summary>
    Removed,
    /// <summary>Não bate com nada — candidata a espaço inútil.</summary>
    Unknown,
    /// <summary>Do Windows/sistema/launchers/credenciais: não mexer.</summary>
    System,
}

/// <summary>Uma pasta OU um arquivo solto da pasta escaneada, com a que programa pertence e as provas de uso.</summary>
public sealed class FolderEntry
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string RootLabel { get; init; }
    /// <summary>True = arquivo solto dentro da pasta escaneada (ex.: .claude.json); false = pasta.</summary>
    public bool IsFile { get; init; }
    public FolderAssoc Assoc { get; set; }
    /// <summary>Programa/ferramenta a que o item (provavelmente) pertence.</summary>
    public string? Program { get; set; }
    /// <summary>Palpite para itens não associados, tirado do conteúdo (produto/fabricante dentro dos .exe/.dll).</summary>
    public string? Hint { get; set; }
    public string Reason { get; set; } = "";
    public int Confidence { get; set; }
    public long SizeBytes { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public bool IsEmpty { get; set; }
    public FolderStats? Stats { get; set; }
    /// <summary>Provas de quem é o dono (o que levou à classificação), para mostrar ao usuário.</summary>
    public List<string> Proofs { get; init; } = new();
    /// <summary>Arquivos do próprio usuário (ex.: projeto de código): nunca "certeza alta" de inútil.</summary>
    public bool IsUserContent { get; init; }
    /// <summary>Provas de uso e certeza de ser inútil (null para itens do sistema).</summary>
    public UsageReport? Usage { get; set; }
    /// <summary>Pronto para a tela de revisão/quarentena (risco e motivo já classificados).</summary>
    public required Finding Finding { get; init; }
}

/// <summary>
/// "Escanear pastas": lista as subpastas E os arquivos soltos dos locais escolhidos (AppData, ProgramData, pasta do usuário, Documentos…)
/// e diz a que programa/ferramenta cada item provavelmente pertence — e se há provas de que ainda é usado.
/// </summary>
public static partial class FolderAudit
{
    /// <param name="IncludeFiles">Lista também os arquivos soltos da raiz (em Documentos fica desligado: são seus documentos).</param>
    public sealed record Root(string Path, string Label, FindingCategory Category, bool IncludeFiles = true);

    public static List<Root> DefaultRoots() => new()
    {
        new(KnownDirs.Roaming, @"AppData\Roaming", FindingCategory.Saves),
        new(KnownDirs.Local, @"AppData\Local", FindingCategory.Saves),
        new(KnownDirs.LocalLow, @"AppData\LocalLow", FindingCategory.Saves),
        new(KnownDirs.ProgramData, "ProgramData", FindingCategory.UserData),
        new(KnownDirs.Documents, "Documentos", FindingCategory.Saves, IncludeFiles: false),
        new(KnownDirs.UserProfile, L.T("Pasta do usuário"), FindingCategory.UserData),
    };

    public static Root CustomRoot(string path) => new(path, PathUtil.Leaf(path), FindingCategory.UserData);

    // ---------------- Índice de "donos" (programas) ----------------

    internal sealed class OwnerIndex
    {
        public readonly Dictionary<string, string> Exact = new();       // token exato → programa
        public readonly Dictionary<string, string> Publishers = new();  // fabricante → um programa dele
        public readonly Dictionary<string, string> Words = new();       // palavra marcante do nome → programa (só "provavelmente")

        public void AddExact(string? t, string name)
        {
            if (string.IsNullOrEmpty(t) || t.Length < 4 || NameMatcher.NeverMatch.Contains(t) || EvidenceBuilder.GenericExe.Contains(t)) return;
            Exact.TryAdd(t, name);
        }

        public void AddWord(string w, string name)
        {
            if (w.Length >= 6 && !EvidenceBuilder.GenericWords.Contains(w) && !NameMatcher.NeverMatch.Contains(w)) Words.TryAdd(w, name);
        }

        public (FolderAssoc assoc, string program, int conf, string reason)? Match(string leaf, FolderAssoc exactKind, FolderAssoc likelyKind)
        {
            var n = TextNorm.Compact(leaf);
            if (n.Length < 3) return null;
            if (Exact.TryGetValue(n, out var p)) return (exactKind, p, 90, L.F($"O nome é o de “{p}”"));
            if (Publishers.TryGetValue(n, out var pp)) return (exactKind, pp, 75, L.F($"Item do fabricante de “{pp}”"));
            if (Words.TryGetValue(n, out var wp)) return (likelyKind, wp, 60, L.F($"O nome é uma palavra do nome de “{wp}”"));

            (FolderAssoc, string, int, string)? best = null;
            void Offer(int conf, string prog, string why) { if (best is null || conf > best.Value.Item3) best = (likelyKind, prog, conf, why); }
            foreach (var (t, prog) in Exact)
            {
                if (t.Length >= 6 && n.Contains(t)) Offer(55, prog, L.F($"O nome contém “{t}” (de “{prog}”)"));
                else if (t.Length >= 5 && n.Length > t.Length && n.StartsWith(t)) Offer(55, prog, L.F($"O nome começa com “{t}” (de “{prog}”)"));
                else if (n.Length >= 6 && t.StartsWith(n) && n.Length >= t.Length * 0.6) Offer(50, prog, L.F($"Nome parecido com o de “{prog}”"));
                else if (n.Length >= 4 && t.Length >= n.Length + 3 && t.Contains(n)) Offer(45, prog, L.F($"O nome aparece no nome de “{prog}”"));
            }
            foreach (var (t, prog) in Publishers)
            {
                if (n.Length >= 5 && t.StartsWith(n)) Offer(65, prog, L.F($"Item do fabricante de “{prog}”"));
                else if (t.Length >= 6 && n.Contains(t)) Offer(60, prog, L.F($"O nome contém o fabricante “{t}” (de “{prog}”)"));
            }
            return best;
        }
    }

    private static OwnerIndex BuildIndex(IEnumerable<InstalledApp> apps)
    {
        var idx = new OwnerIndex();
        foreach (var a in apps)
        {
            foreach (var v in TextNorm.NameVariants(a.Name)) idx.AddExact(v, a.Name);
            foreach (var w in TextNorm.Words(a.Name)) idx.AddWord(w, a.Name);
            foreach (var p in TextNorm.PublisherVariants(a.Publisher)) if (p.Length >= 4 && !NameMatcher.NeverMatch.Contains(p)) idx.Publishers.TryAdd(p, a.Name);
            if (a.Source == AppSource.Epic && a.StoreId != null) idx.AddExact(TextNorm.Compact(a.StoreId), a.Name);
            var dirs = EvidenceBuilder.ResolveInstallDirs(a).ToList();
            var loc = PathUtil.Normalize(a.InstallLocation);
            if (loc != null && !dirs.Contains(loc, StringComparer.OrdinalIgnoreCase)) dirs.Add(loc);
            foreach (var d in dirs)
            {
                idx.AddExact(EvidenceBuilder.MeaningfulLeaf(d), a.Name);
                // Pastas acima da instalação (ex.: BraveSoftware\Brave-Browser\Application) também identificam o programa/fabricante.
                var up = System.IO.Path.GetDirectoryName(d);
                for (int i = 0; i < 2 && up is { Length: > 3 } && !ProtectionList.CheckPath(up).blocked; i++, up = System.IO.Path.GetDirectoryName(up))
                    idx.AddExact(TextNorm.Compact(PathUtil.Leaf(up)), a.Name);
                foreach (var exe in PathUtil.Files(d, "*.exe"))
                {
                    var t = TextNorm.Compact(System.IO.Path.GetFileNameWithoutExtension(exe));
                    if (!t.StartsWith("unins")) idx.AddExact(t, a.Name);
                }
            }
            foreach (var e in a.KnownExePaths.Concat(new[] { a.MainExePath, PathUtil.ExtractExePath(a.DisplayIcon) }))
                if (e != null) idx.AddExact(TextNorm.Compact(System.IO.Path.GetFileNameWithoutExtension(e)), a.Name);
        }
        return idx;
    }

    /// <summary>Tudo o que a classificação precisa saber sobre o PC.</summary>
    /// <param name="LiveNames">Nome e fabricante (compactos) de cada programa vivo → nome do programa, SEM o filtro de nomes comuns
    /// (só para casamento exato: "Riot Games" ↔ fabricante "Riot Games, Inc").</param>
    /// <param name="Refs">Tudo o que aponta para algum caminho, com o dono de cada referência.</param>
    /// <param name="Running">Executáveis em execução agora.</param>
    internal sealed record Ctx(OwnerIndex Live, OwnerIndex Ghost, ConfigIndex Cfg, ToolPresence Presence,
        Dictionary<string, string> LiveNames, ReferenceIndex Refs, List<string> Running);

    private static Dictionary<string, string> BuildLiveNames(IEnumerable<InstalledApp> apps)
    {
        var map = new Dictionary<string, string>();
        foreach (var a in apps)
        {
            foreach (var v in TextNorm.NameVariants(a.Name)) if (v.Length >= 3) map.TryAdd(v, a.Name);
            foreach (var p in TextNorm.PublisherVariants(a.Publisher))
                if (p.Length >= 3 && !p.StartsWith("microsoft") && !KnownFolders.IsGenericName(p)) map.TryAdd(p, a.Name);
        }
        foreach (var k in map.Keys.Where(KnownFolders.IsGenericName).ToList()) map.Remove(k);
        return map;
    }

    /// <summary>A ferramenta (ex.: npm, claude, docker) está neste PC? Executável no PATH, programa instalado ou citada nas configurações.</summary>
    internal sealed class ToolPresence
    {
        private readonly HashSet<string> _tokens;
        public ToolPresence(IEnumerable<string> pathNames, IEnumerable<string> liveTokens, ConfigIndex cfg)
        {
            _tokens = new HashSet<string>(pathNames);
            foreach (var t in liveTokens) _tokens.Add(t);
            foreach (var t in cfg.Mentions.Keys) _tokens.Add(t);
        }
        public bool IsPresent(string[] probes) => probes.Any(_tokens.Contains);
    }

    private static HashSet<string> PathExecutables()
    {
        var set = new HashSet<string>();
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    var ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".exe" or ".cmd" or ".bat" or ".ps1" or ".com") set.Add(TextNorm.Compact(System.IO.Path.GetFileNameWithoutExtension(f)));
                }
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        return set;
    }

    // ---------------- Varredura ----------------

    public static async Task<List<FolderEntry>> ScanAsync(IReadOnlyList<Root> roots, IReadOnlyList<InstalledApp> installed, IReadOnlyList<InstalledApp> portable,
        IProgress<string>? progress = null, Action<FolderEntry>? onEntry = null, CancellationToken ct = default, string? profileDir = null)
    {
        progress?.Report(L.T("Lendo os programas instalados…"));
        var live = installed.Where(a => !OrphanFinder.IsBrokenEntry(a)).Concat(portable).ToList();
        var liveIdx = await Task.Run(() => BuildIndex(live), ct);

        progress?.Report(L.T("Procurando provas de programas já removidos…"));
        var ghosts = await Task.Run(() => OrphanFinder.FindGhosts(installed, portable, ct), ct);
        var ghostIdx = BuildIndex(ghosts);

        progress?.Report(L.T("Lendo as configurações das ferramentas (Claude, MCP, Git, npm…)…"));
        var cfg = await Task.Run(() => ConfigIndex.Build(profileDir), ct);
        var pathNames = await Task.Run(PathExecutables, ct);

        // As provas de "quem usa" são também as melhores provas de "de quem é": monta ANTES de classificar.
        progress?.Report(L.T("Reunindo quem aponta para cada pasta (atalhos, serviços, tarefas, registro)…"));
        var cmdLines = await Task.Run(LiveUse.RunningCommandLines, ct);
        var refs = await Task.Run(() => ReferenceIndex.Build(live, progress, ct, cfg, cmdLines), ct);
        var running = await Task.Run(LiveUse.RunningImages, ct);
        var cx = new Ctx(liveIdx, ghostIdx, cfg, new ToolPresence(pathNames, liveIdx.Exact.Keys.Concat(liveIdx.Words.Keys), cfg),
            BuildLiveNames(live), refs, running);

        // Candidatos: subpastas e (se a raiz permitir) arquivos soltos diretos das raízes escolhidas.
        var candidates = new List<(string path, bool isFile, Root root)>();
        foreach (var r in roots.DistinctBy(r => r.Path.ToLowerInvariant()))
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(r.Path)) continue;
            progress?.Report(L.F($"Lendo {r.Label}…"));
            foreach (var d in PathUtil.Dirs(r.Path)) candidates.Add((d, false, r));
            if (r.IncludeFiles) foreach (var f in PathUtil.Files(r.Path)) candidates.Add((f, true, r));
        }

        var entries = new List<FolderEntry>();
        var gate = new object();
        int done = 0;
        var total = candidates.Count;
        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (c, token) =>
        {
            try
            {
                var e = Classify(c.path, c.isFile, c.root, cx);
                lock (gate) entries.Add(e);
                onEntry?.Invoke(e);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
            var n = Interlocked.Increment(ref done);
            if (n % 10 == 0 || n == total) progress?.Report(L.F($"Analisando… {n}/{total}"));
            return ValueTask.CompletedTask;
        });

        // Provas de uso: o que está aberto agora, o que aponta para o item no sistema, o que roda por linha de comando, quando foi mexido.
        var targets = entries.Where(e => e.Assoc != FolderAssoc.System).ToList();
        if (targets.Count > 0)
        {
            progress?.Report(L.T("Reunindo provas de uso de cada item…"));
            var analyzer = new UsageAnalyzer(refs, running);
            int analyzed = 0;
            await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (e, token) =>
            {
                try { e.Usage = analyzer.Analyze(e, e.Stats ?? FolderStats.Empty); ApplyUsage(e); }
                catch (OperationCanceledException) { throw; }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                var n = Interlocked.Increment(ref analyzed);
                if (n % 10 == 0 || n == targets.Count) progress?.Report(L.F($"Checando se estão em uso… {n}/{targets.Count}"));
                return ValueTask.CompletedTask;
            });
        }

        return entries.OrderBy(Rank).ThenByDescending(e => e.SizeBytes).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Ordem da lista: primeiro o que é mais provável de ser inútil.</summary>
    internal static int Rank(FolderEntry e) => e.Assoc == FolderAssoc.System ? 6 : e.Usage?.Certainty switch
    {
        UselessCertainty.High => 0,
        UselessCertainty.Medium => 1,
        UselessCertainty.Low => e.Assoc is FolderAssoc.Unknown or FolderAssoc.Removed ? 2 : 3,
        UselessCertainty.InUse => 4,
        _ => 5,
    };

    /// <summary>Reflete as provas de uso no achado que vai para a revisão (risco e motivo).</summary>
    internal static void ApplyUsage(FolderEntry e)
    {
        var u = e.Usage; if (u is null) return;
        var f = e.Finding;
        foreach (var s in u.Signals.Where(x => x.Kind != SignalKind.Info || x.Weight > 0).OrderBy(x => x.Weight).Take(4)) f.Reasons.Add(s.Text);
        if (u.Certainty == UselessCertainty.InUse)
        {
            f.Risk = RiskLevel.Dangerous;
            f.RiskReason = L.T("EM USO — ") + u.Summary(2);
        }
        else if (e.Assoc is FolderAssoc.Unknown or FolderAssoc.Removed or FolderAssoc.Likely)
        {
            f.Risk = RiskLevel.Caution;
            f.RiskReason = $"{u.Label}. {u.Summary(2)}";
        }
    }

    private static FolderStats StatsForFile(FileInfo fi) =>
        new(fi.Length, fi.Length > 0 ? 1 : 0,
            fi.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
            fi.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
            fi.LastWriteTimeUtc, new List<string> { fi.FullName }, false);

    private static FolderEntry Classify(string path, bool isFile, Root root, Ctx cx)
    {
        var name = PathUtil.Leaf(path);                                                   // arquivos: com extensão
        var prot = ProtectionList.CheckPath(path);
        var id = Identify(path, name, isFile, cx);
        var assoc = id.Assoc; var program = id.Program; var reason = id.Reason; var conf = id.Conf;

        long size = 0; bool empty = false; string? hint = id.Hint; FolderStats? stats = null;
        DateTime last = DateTime.MinValue;
        try { last = isFile ? File.GetLastWriteTimeUtc(path) : Directory.GetLastWriteTimeUtc(path); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        if (assoc != FolderAssoc.System)
        {
            if (isFile)
            {
                try { stats = StatsForFile(new FileInfo(path)); size = stats.Size; empty = size == 0; } catch { stats = FolderStats.Empty; empty = true; }
                if (assoc == FolderAssoc.Unknown)
                {
                    if (empty) reason = L.T("Arquivo vazio");
                    else hint = FileHint(path) ?? hint;
                }
            }
            else
            {
                stats = FolderStats.Walk(path);
                size = stats.Size;
                empty = PathUtil.EntryCount(path) == 0;
                if (assoc == FolderAssoc.Unknown)
                {
                    if (empty) reason = L.T("Pasta vazia");
                }
            }
        }

        var f = new Finding { Kind = isFile ? FindingKind.File : FindingKind.Directory, Path = path, Category = root.Category, Confidence = conf, SizeBytes = size };
        f.Reasons.Add(reason);
        foreach (var pr in id.Proofs.Skip(1).Take(3)) f.Reasons.Add(pr);
        switch (assoc)
        {
            case FolderAssoc.System:
                f.IsBlocked = prot.blocked; f.Risk = RiskLevel.Dangerous; f.RiskReason = reason; break;
            case FolderAssoc.Installed:
                f.Risk = RiskLevel.Dangerous; f.RiskReason = L.F($"Pertence a “{program}” (em uso neste PC) — remover pode apagar dados dele"); break;
            case FolderAssoc.Likely:
                f.Risk = RiskLevel.Caution; f.RiskReason = L.F($"Provavelmente pertence a “{program}” — confira antes"); break;
            case FolderAssoc.Removed:
                f.Risk = RiskLevel.Caution; f.RiskReason = L.F($"Sobra de “{program}” (não está mais neste PC) — pode ter saves ou configurações"); break;
            default:
                f.Risk = RiskLevel.Caution;
                f.RiskReason = empty ? isFile ? L.T("Arquivo vazio") : L.T("Pasta vazia") : hint != null ? L.F($"Não associado a programa instalado — o conteúdo lembra “{hint}”") : L.F($"Não associado a nenhum programa instalado — confira o conteúdo antes");
                break;
        }
        return new FolderEntry
        {
            Path = path, Name = name, RootLabel = root.Label, IsFile = isFile, Assoc = assoc, Program = program, Hint = hint, Reason = reason, Confidence = conf,
            SizeBytes = size, LastWriteUtc = last, IsEmpty = empty, Finding = f, Stats = stats,
            Proofs = id.Proofs, IsUserContent = id.UserContent,
        };
    }

    /// <summary>Palpite para um arquivo solto: dono pelos metadados (.exe/.dll) ou pelo tipo (log, temporário, backup).</summary>
    private static string? FileHint(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".exe" or ".dll")
        {
            var id = ExeInfo.Read(path);
            var who = id.Product ?? id.Company;
            if (!string.IsNullOrWhiteSpace(who) && !who.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)) return who;
        }
        return ext switch
        {
            ".log" => L.T("arquivo de log"),
            ".tmp" or ".temp" => L.T("arquivo temporário"),
            ".bak" or ".old" or ".backup" => L.T("cópia de segurança antiga"),
            ".dmp" => L.T("dump de travamento"),
            _ => null,
        };
    }

    /// <summary>Produto/fabricante gravado dentro de algum .exe/.dll da pasta (ignora Windows/Microsoft, que só aparecem por DLLs embutidas).</summary>
    internal static (string? product, string? company)? PeInfo(string dir)
    {
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            // Os .exe dizem de quem é a pasta; .dll muitas vezes são bibliotecas de terceiros embutidas — ficam para o fim.
            var bins = Directory.EnumerateFiles(dir, "*.*", opts)
                .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Take(200).OrderBy(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(f => f.Count(ch => ch == '\\')).Take(8);
            foreach (var f in bins)
            {
                var id = ExeInfo.Read(f);
                bool Ms(string? x) => x != null && (x.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) || x.StartsWith("Windows", StringComparison.OrdinalIgnoreCase));
                if (Ms(id.Product) || Ms(id.Company)) continue;
                if (string.IsNullOrWhiteSpace(id.Product) && string.IsNullOrWhiteSpace(id.Company)) continue;
                return (id.Product, id.Company);
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return null;
    }
}
