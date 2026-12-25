using System.Security.AccessControl;
using System.Security.Principal;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Orphans;

/// <summary>
/// Identificador de pastas por EVIDÊNCIAS do próprio PC (não por listas de nomes):
/// quem aponta para a pasta (programa instalado, atalho, serviço, tarefa, processo, chave do registro do fabricante),
/// o que roda de dentro dela, quem fez os executáveis, de quem são as subpastas e, por último, o nome.
/// Regra de ouro: "Sistema" só com prova de sistema; sem prova de nada → "Não associado" com o motivo.
/// </summary>
public static partial class FolderAudit
{
    internal sealed record Identity(FolderAssoc Assoc, string? Program, int Conf, string Reason, List<string> Proofs,
        bool UserContent = false, string? Hint = null);

    private sealed class Candidate
    {
        public required string Program { get; init; }
        public bool Live { get; set; }
        public int Best { get; set; }
        public List<string> Proofs { get; } = new();
        public int Score => Math.Min(99, Best + 5 * Math.Max(0, Proofs.Count - 1));   // provas independentes somam um pouco
    }

    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private static bool OwnedByTrustedInstaller(string dir)
    {
        try
        {
            var owner = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            return owner is SecurityIdentifier sid && sid.Equals(TrustedInstaller);
        }
        catch { return false; }
    }

    private static Identity Sys(string reason, string? program = null) => new(FolderAssoc.System, program, 100, reason, new List<string> { reason });

    internal static Identity Identify(string path, string name, bool isFile, Ctx cx)
    {
        var key = isFile ? System.IO.Path.GetFileNameWithoutExtension(name) : name;
        var compact = TextNorm.Compact(key);

        // ---- 1) Provas de sistema (as únicas que levam a "Sistema") ----
        var prot = ProtectionList.CheckPath(path);
        if (prot.blocked || prot.reason != null) return Sys(prot.reason ?? L.T("Item essencial do sistema"));
        if (isFile && KnownFolders.IsWindowsProfileFile(name)) return Sys(L.T("Arquivo do perfil do Windows"));
        if (KnownFolders.WindowsItem(name, isFile) is { } win) return Sys(win);
        if (!isFile && compact == "ssh" && PathUtil.IsStrictlyUnder(path, KnownDirs.ProgramData)) return Sys(L.T("OpenSSH do Windows (configuração e chaves do servidor)"));

        var kb = isFile ? KnownFolders.LookupFile(name) : KnownFolders.Lookup(name);
        if (kb is { Kind: KnownKind.Personal }) return Sys(kb.Owner, L.T("pasta pessoal"));
        if (kb is { Kind: KnownKind.Secret }) return Sys(kb.Owner, "credenciais");
        if (kb is { Kind: KnownKind.Shared }) return Sys(kb.Owner, L.T("várias ferramentas"));
        if (!isFile && OwnedByTrustedInstaller(path)) return Sys(L.T("Componente do Windows (o dono no disco é o TrustedInstaller)"));

        // ---- 2) Ferramenta conhecida (ex.: .npm, .claude.json): a ferramenta está neste PC? ----
        if (kb != null)
        {
            var what = kb.Kind == KnownKind.Cache ? "Cache" : L.T("Dados/configuração");
            if (cx.Presence.IsPresent(kb.Probes))
            {
                var assoc = kb.Kind == KnownKind.Cache ? FolderAssoc.Likely : FolderAssoc.Installed;
                var why = L.F($"{what} de “{kb.Owner}” — a ferramenta está neste PC");
                return new(assoc, kb.Owner, kb.Kind == KnownKind.Cache ? 70 : 85, why, new List<string> { why });
            }
            var gone = L.F($"Sobra de “{kb.Owner}”: a ferramenta não foi encontrada neste PC (nem no PATH, nem nos programas instalados, nem citada nas configurações)");
            return new(FolderAssoc.Removed, kb.Owner, 65, gone, new List<string> { gone });
        }

        // ---- 3) Arquivos do próprio usuário (projeto de código, repositório): não é pasta de programa ----
        if (!isFile && KnownFolders.UserProjectMarker(path) is { } marker)
        {
            var why = L.F($"Parece um projeto/arquivos seus (contém {marker}) — não é pasta de programa");
            return new(FolderAssoc.Unknown, null, 60, why, new List<string> { why }, UserContent: true, Hint: L.T("projeto seu"));
        }

        // ---- 4) Provas de dono, de todas as fontes ----
        var cands = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        void Offer(string program, bool live, int score, string proof)
        {
            if (string.IsNullOrWhiteSpace(program)) return;
            if (!cands.TryGetValue(program, out var c)) cands[program] = c = new Candidate { Program = program };
            c.Live |= live;
            c.Best = Math.Max(c.Best, score);
            if (!c.Proofs.Contains(proof)) c.Proofs.Add(proof);
        }
        // Nome de quem aponta → programa instalado correspondente, quando houver (ex.: atalho "VALORANT" → "VALORANT").
        string? Resolve(string owner)
        {
            var m = cx.Live.Match(owner, FolderAssoc.Installed, FolderAssoc.Likely);
            if (m is { conf: >= 75 } mm) return mm.program;
            return cx.LiveNames.TryGetValue(TextNorm.Compact(owner), out var app) ? app : null;
        }
        string Canonical(string owner)
        {
            if (Resolve(owner) is { } app) return app;
            // Nome de processo (ex.: "steamwebhelper"): usa o produto gravado no executável que está rodando ("Steam").
            var img = cx.Running.FirstOrDefault(i => System.IO.Path.GetFileNameWithoutExtension(i).Equals(owner, StringComparison.OrdinalIgnoreCase));
            if (img == null) return owner;
            // Pastas acima do executável: a primeira que é de um programa instalado (ex.: …\Steam\bin\cef\steamwebhelper.exe → "Steam").
            var parents = new List<string>();
            for (var d = System.IO.Path.GetDirectoryName(img); d is { Length: > 3 } && parents.Count < 5; d = System.IO.Path.GetDirectoryName(d)) parents.Add(PathUtil.Leaf(d));
            foreach (var leaf in parents) if (!KnownFolders.IsGenericName(TextNorm.Compact(leaf)) && Resolve(leaf) is { } byDir) return byDir;
            var id = ExeInfo.Read(img);
            foreach (var cand in new[] { id.Product, id.Company })
            {
                if (string.IsNullOrWhiteSpace(cand) || cand.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)) continue;
                if (Resolve(cand) is { } byProduct) return byProduct;
                // "Steam Client WebHelper" dentro de …\Steam\…: o nome da pasta que inicia o produto é o nome do programa.
                var root = parents.FirstOrDefault(l => l.Length >= 3 && cand.StartsWith(l, StringComparison.OrdinalIgnoreCase) && !KnownFolders.IsGenericName(TextNorm.Compact(l)));
                return root ?? cand;
            }
            return owner;
        }
        // Nome de pasta da Microsoft/Windows: só prova forte (algo instalado/rodando daqui) tira ela do sistema — nunca só o nome.
        bool msName = !isFile && (compact.StartsWith("windows") || compact.StartsWith("microsoft"));
        string? driverByRef = null, driverByContent = null, contentHint = null;

        // 4a) Quem aponta para a pasta: programa instalado aqui dentro, atalho, serviço, tarefa, inicialização, processo, registro do fabricante.
        foreach (var r in cx.Refs.Find(path))
        {
            if (!r.TargetExists || r.Owner is null) continue;
            if (r.Strong)
            {
                var installedHere = r.Source.StartsWith(L.T("Programa instalado: {0}").Split('{')[0], StringComparison.Ordinal);
                Offer(Canonical(r.Owner), true, installedHere ? 92 : 82,
                    installedHere ? L.F($"“{r.Owner}” está instalado aqui dentro") : L.F($"{r.Source} aponta para cá"));
            }
            else if (Resolve(r.Owner) is { } regApp) Offer(regApp, true, 58, L.F($"A chave do registro de “{r.Owner}” cita esta pasta"));
            else if (KnownFolders.DriverVendor(r.Owner, false) is { } dv) driverByRef ??= dv;   // chave do driver (ex.: HKLM\SOFTWARE\AMD)
            else if (!msName) Offer(r.Owner, true, 50, L.F($"A chave do registro “{r.Owner}” cita esta pasta"));
        }

        // 4b) Programa rodando de dentro da pasta.
        foreach (var img in cx.Running)
        {
            if (!PathUtil.IsUnderOrEqual(img, path)) continue;
            var id = ExeInfo.Read(img);
            var owner = id.Product ?? id.Company ?? System.IO.Path.GetFileNameWithoutExtension(img);
            if (KnownFolders.DriverVendor(id.Company, false) is null || cx.Live.Match(owner, FolderAssoc.Installed, FolderAssoc.Likely) != null)
                Offer(Canonical(owner), true, 86, L.F($"Programa em execução roda daqui: {System.IO.Path.GetFileName(img)}"));
        }

        if (msName) goto decide;

        // 4c) Nome: igual ao de um programa instalado (índice com filtro de genéricos) …
        if (cx.Live.Match(key, FolderAssoc.Installed, FolderAssoc.Likely) is { } m1) Offer(m1.program, true, m1.conf, m1.reason);
        // … ou exatamente igual ao NOME ou FABRICANTE de um programa instalado, mesmo que o nome seja "comum" (ex.: "Riot Games").
        if (!KnownFolders.IsGenericName(compact) && cx.LiveNames.TryGetValue(compact, out var byName))
            Offer(byName, true, 80, L.F($"Mesmo nome do programa ou do fabricante de “{byName}”"));

        // 4d) Pasta de fabricante: de quem são as subpastas?
        if (!isFile && Best(cands) < 80)
        {
            foreach (var sub in PathUtil.Dirs(path).Take(40))
            {
                var leaf = PathUtil.Leaf(sub);
                var lc = TextNorm.Compact(leaf);
                if (KnownFolders.IsGenericName(lc)) continue;
                if (cx.Live.Match(leaf, FolderAssoc.Installed, FolderAssoc.Likely) is { conf: >= 75 } sm)
                    Offer(sm.program, true, 76, L.F($"A subpasta “{leaf}” é de “{sm.program}”, que está instalado"));
                else if (cx.LiveNames.TryGetValue(lc, out var sn))
                    Offer(sn, true, 74, L.F($"A subpasta “{leaf}” é de “{sn}”, que está instalado"));
                else if (cx.Ghost.Match(leaf, FolderAssoc.Removed, FolderAssoc.Removed) is { conf: >= 75 } gm)
                    Offer(gm.program, false, 62, L.F($"A subpasta “{leaf}” é de “{gm.program}”, que já foi removido"));
            }
        }

        // 4e) Conteúdo: quem fez os .exe/.dll daqui.
        if (!isFile && Best(cands) < 75 && PeInfo(path) is { } pe)
        {
            var who = pe.company ?? pe.product;
            var viaProduct = pe.product != null ? cx.Live.Match(pe.product, FolderAssoc.Likely, FolderAssoc.Likely) : null;
            var viaCompany = pe.company != null ? cx.Live.Match(pe.company, FolderAssoc.Likely, FolderAssoc.Likely) : null;
            var contentOwner = (viaProduct ?? viaCompany)?.program
                ?? (pe.company != null && cx.LiveNames.TryGetValue(TextNorm.Compact(pe.company), out var byCompany) ? byCompany : null);
            // O conteúdo só decide sozinho quando não há outra pista; se já há um candidato, ele só reforça o MESMO programa
            // (uma DLL de terceiros embutida não pode "roubar" a pasta de quem a usa).
            if (contentOwner != null && (cands.Count == 0 || cands.ContainsKey(contentOwner)))
                Offer(contentOwner, true, 66, L.F($"Os executáveis daqui são de “{who}” — o mesmo de “{contentOwner}”"));
            else if (contentOwner == null)
            {
                driverByContent = KnownFolders.DriverVendor(pe.company, false);
                contentHint = pe.product != null && pe.company != null && !pe.product.Contains(pe.company, StringComparison.OrdinalIgnoreCase)
                    ? $"{pe.product} ({pe.company})" : who;
            }
        }

        // 4f) Programa já removido e citações em configurações (Claude, MCP, Git…).
        if (cx.Ghost.Match(key, FolderAssoc.Removed, FolderAssoc.Removed) is { } g)
            Offer(g.program, false, Math.Min(g.conf, 85), L.T("Sobra de programa já removido: ") + g.reason);
        // Nome genérico (cache, data…) aparece em qualquer arquivo de configuração: citação assim não prova de quem é a pasta.
        if (!KnownFolders.IsGenericName(compact) && cx.Cfg.FindMention(key.TrimStart('.')) is { } mn)
        {
            var proof = L.F($"O nome “{key}” é citado na configuração {mn.source}");
            var top = cands.Values.Where(c => c.Live).OrderByDescending(c => c.Score).FirstOrDefault();
            if (top != null) { if (!top.Proofs.Contains(proof)) top.Proofs.Add(proof); }          // reforça quem já é suspeito
            else if (cands.Count == 0) Offer(L.F($"citada em {mn.source}"), true, mn.exact ? 70 : 55, proof);
        }

        // ---- 5) Decisão ----
        decide:
        var best = cands.Values.OrderByDescending(c => c.Score).ThenByDescending(c => c.Live).FirstOrDefault();
        if (best != null)
        {
            var assoc = !best.Live ? FolderAssoc.Removed : best.Score >= 75 ? FolderAssoc.Installed : FolderAssoc.Likely;
            var proofs = best.Proofs.ToList();
            foreach (var other in cands.Values.Where(c => c != best).OrderByDescending(c => c.Score).Take(2))
                proofs.Add(L.F($"Também lembra “{other.Program}”: {other.Proofs[0]}"));
            return new(assoc, best.Program, best.Score, best.Proofs[0], proofs);
        }

        // ---- 6) Sem dono provado ----
        if (msName) return Sys(L.T("Componente do Windows/Microsoft"));
        var driver = driverByContent ?? driverByRef ?? KnownFolders.DriverVendor(key, prefix: true);
        if (driver != null && !isFile)
            return new(FolderAssoc.System, $"driver {driver}", 90,
                L.F($"Dados do driver/hardware {driver} — nenhum programa instalado ligado a ela"), new List<string> { L.F($"Dados do driver/hardware {driver}") });
        if (name.Contains(".tmp", StringComparison.OrdinalIgnoreCase))
            return new(FolderAssoc.Unknown, null, 50, L.T("Temporário de instalação (pode sobrar quando um instalador fecha no meio)"), new List<string> { L.T("Nome de item temporário (.tmp)") }, Hint: L.T("temporário de instalador"));
        if (KnownFolders.IsGenericName(compact))
            return new(FolderAssoc.Unknown, null, 35, L.T("Nome genérico — não indica de quem é; confira o conteúdo"), new List<string> { L.T("O nome é genérico e nada no PC aponta para cá") }, Hint: contentHint);
        var none = L.T("Nenhuma prova de dono: o nome não bate com programa instalado ou removido e nada no sistema aponta para cá");
        return new(FolderAssoc.Unknown, null, 40, none, new List<string> { none }, Hint: contentHint);
    }

    private static int Best(Dictionary<string, Candidate> cands) => cands.Count == 0 ? 0 : cands.Values.Max(c => c.Score);
}
