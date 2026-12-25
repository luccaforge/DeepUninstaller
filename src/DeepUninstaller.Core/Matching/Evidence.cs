using System.Text.RegularExpressions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Monitor;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Matching;

/// <param name="IsComponentOfTarget">Componente (plugin/addon) instalado dentro da pasta do programa alvo — sai junto com ele.</param>
public sealed record OtherApp(string Name, List<string> InstallDirs, HashSet<string> Tokens, HashSet<string> PublisherTokens, bool IsComponentOfTarget = false);

/// <summary>Tudo o que sabemos sobre o programa alvo — capturado ANTES de rodar o desinstalador oficial.</summary>
public sealed class Evidence
{
    public required InstalledApp App { get; init; }
    public List<string> InstallDirs { get; } = new();
    public HashSet<string> NameTokens { get; } = new();
    public HashSet<string> FolderTokens { get; } = new();
    public HashSet<string> PublisherTokens { get; } = new();
    public HashSet<string> ExeTokens { get; } = new();
    /// <summary>Palavras marcantes do nome (ex.: "zomboid" em "Project Zomboid") — evidência fraca.</summary>
    public HashSet<string> WordTokens { get; } = new();
    public string? ProductGuid { get; set; }
    public InstallTrace? Trace { get; set; }
    public List<OtherApp> OtherApps { get; } = new();
    public bool PublisherHasOtherApps { get; set; }
    /// <summary>Nomes de arquivo dos executáveis (para Prefetch, CrashDumps, relatórios de erro).</summary>
    public HashSet<string> ExeFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>O alvo é um COMPONENTE instalado dentro da pasta de outro programa (o principal): essas pastas nunca são removidas.</summary>
    public List<(string Dir, string Host)> HostDirs { get; } = new();
    /// <summary>O alvo é o programa PRINCIPAL e estes componentes estão dentro da pasta dele.</summary>
    public List<string> HostedComponents { get; } = new();
    public bool IsInsideHost(string path) => HostDirs.Any(h => PathUtil.IsUnderOrEqual(path, h.Dir));
    public List<string> Warnings { get; } = new();
    /// <summary>Arquivos (não pastas) do programa: o exe de um programa solto que não tem pasta própria.</summary>
    public List<string> ExtraFiles { get; } = new();
    /// <summary>Caminhos que a internet documenta para este programa (já validados por PathTemplate).</summary>
    public List<DocumentedPath> OnlinePaths { get; } = new();
    /// <summary>Fabricante/desenvolvedora informada pela internet — evidência fraca.</summary>
    public HashSet<string> OnlineDeveloperTokens { get; } = new();
    /// <summary>Resumo das fontes consultadas, mostrado no cartão de evidências.</summary>
    public List<string> OnlineSources { get; } = new();

    public bool IsUnderInstallDir(string path) => InstallDirs.Any(d => PathUtil.IsUnderOrEqual(path, d));
    public bool IsExtraFile(string path) => ExtraFiles.Any(f => f.Equals(path, StringComparison.OrdinalIgnoreCase));
    public bool References(string? data) => PathUtil.References(data, InstallDirs) || (ExtraFiles.Count > 0 && ReferencesFile(data));

    private bool ReferencesFile(string? data)
    {
        if (string.IsNullOrEmpty(data)) return false;
        var text = UserContext.ExpandForUser(data).Replace('/', '\\');
        return ExtraFiles.Any(f => text.Contains(f, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Um caminho (arquivo, pasta ou chave do registro) que uma fonte da internet diz pertencer ao programa.</summary>
public sealed record DocumentedPath(FindingKind Kind, string Path, FindingCategory Category, string Source);

public static partial class EvidenceBuilder
{
    /// <summary>Nomes de executáveis genéricos demais para servir de evidência.</summary>
    public static readonly HashSet<string> GenericExe = new()
    {
        "setup", "install", "installer", "uninstall", "uninst", "unins000", "unins001", "uninstaller", "launcher", "update",
        "updater", "autoupdate", "crashreporter", "crashhandler", "crashpad", "crashpadhandler", "helper", "start", "run", "game", "app",
        "main", "client", "server", "config", "settings", "vcredist", "vcredistx64", "vcredistx86", "dxsetup", "dxwebsetup",
        "ue4prereqsetupx64", "ueprereqsetupx64", "notification", "notificationhelper", "service", "agent", "bootstrapper", "elevate",
        "cefprocess", "subprocess", "browser", "webhelper", "unitycrashhandler64", "unitycrashhandler32", "easyanticheat",
        "easyanticheatsetup", "battleye", "beservice", "register", "repair", "report", "bugreport", "errorreporter", "dotnetfx",
        "ndp", "oalinst", "physx", "crashreportclient", "epicwebhelper", "crashsender", "uploader", "reporter", "steam", "steamerrorreporter", "redist", "vc", "touchup", "cleanup", "migrate", "loader"
    };

    [GeneratedRegex(@"vcredist|visual\s*c\+\+|directx|redistributable|redist\b|physx|webview2|\.net\s*(framework|runtime|desktop)|windows\s*(sdk|driver)|openal|xna\s*framework|vulkan\s*runtime|microsoft\s*edge|windows\s*app\s*runtime|windows\s*desktop\s*runtime", RegexOptions.IgnoreCase)]
    public static partial Regex SharedRuntimeRx();

    [GeneratedRegex(@"\\(jre|jdk|java|_?commonredist|redist|redistributables?|prereq\w*|directx|vcredist|dotnet\w*|easyanticheat|battleye|thirdparty|support|installers?|__installer|crashreport\w*)[^\\]*\\", RegexOptions.IgnoreCase)]
    private static partial Regex EmbeddedRuntimeRx();

    private static readonly string[] SystemPublishers = { "microsoft corporation", "nvidia corporation", "advanced micro devices", "intel corporation", "realtek" };

    /// <summary>Palavras comuns demais para identificar um programa sozinhas.</summary>
    public static readonly HashSet<string> GenericWords = new()
    {
        "project", "studio", "studios", "edition", "remastered", "remaster", "definitive", "deluxe", "ultimate", "complete", "collection",
        "online", "launcher", "simulator", "software", "client", "server", "desktop", "windows", "manager", "installer", "update", "player",
        "browser", "driver", "drivers", "runtime", "toolkit", "system", "service", "services", "center", "control", "settings", "director",
        "standard", "professional", "premium", "enhanced", "anniversary", "version", "chapter", "episode", "season", "legends", "battle",
        "master", "extreme", "advanced", "official", "network", "security", "utility", "utilities", "helper", "assistant", "monitor",
        "benchmark", "classic", "special", "limited", "digital", "graphics", "creator", "editor", "viewer", "reader", "converter",
        "microsoft", "redistributable", "framework", "package", "plugin", "plugins", "extension", "office", "studio", "remake", "reloaded",
        "storm", "shippuden", "wild", "requiem", "infinite", "origins", "revolution", "evolution", "chronicles", "returns", "rising",
    };

    /// <summary>Nomes de pasta genéricos demais (ex.: VALORANT\live, Brave\Application).</summary>
    public static readonly HashSet<string> GenericLeaf = new()
    {
        "live", "application", "app", "bin", "bin64", "bin32", "current", "game", "x64", "x86", "win64", "win32", "binaries", "client",
        "release", "latest", "stable", "program", "main", "default", "base", "retail", "beta", "ptr", "launcher", "install", "files",
        // Pastas de compilação/extração que não dizem nada sobre o programa (ex.: Downloads\publish).
        "publish", "dist", "output", "out", "build", "builds", "debug", "novapasta", "newfolder", "portable", "extracted", "unpacked",
    };

    /// <summary>Nome da pasta que identifica o programa, subindo um nível se o nome for genérico.</summary>
    public static string MeaningfulLeaf(string dir)
    {
        var d = dir;
        for (int i = 0; i < 2; i++)
        {
            var leaf = TextNorm.Compact(PathUtil.Leaf(d));
            if (!GenericLeaf.Contains(leaf) && !System.Text.RegularExpressions.Regex.IsMatch(leaf, @"^(v|app)?\d+$")) return leaf;
            var parent = Path.GetDirectoryName(d);
            if (parent is null || parent.Length <= 3) return "";
            d = parent;
        }
        return "";
    }

    /// <summary>Pastas de instalação de um programa: InstallLocation + pasta do desinstalador/ícone (se o nome bater).</summary>
    public static List<string> ResolveInstallDirs(InstalledApp app, List<string>? warnings = null)
    {
        var dirs = new List<string>();
        var nameTokens = TextNorm.NameVariants(app.Name).Where(t => t.Length >= 3).ToList();
        var pubTokens = TextNorm.PublisherVariants(app.Publisher).ToList();
        void TryAdd(string? dir, bool derived)
        {
            dir = PathUtil.Normalize(dir);
            if (dir is null || dirs.Contains(dir, StringComparer.OrdinalIgnoreCase)) return;
            var prot = ProtectionList.CheckPath(dir);
            if (prot.blocked || prot.reason != null)
            {
                if (!derived) warnings?.Add(L.F($"A pasta informada pelo programa ({dir}) é protegida e foi ignorada: {prot.reason}"));
                return;
            }
            if (derived)
            {
                var leaf = MeaningfulLeaf(dir);
                var ok = leaf.Length >= 3 && (nameTokens.Any(t => t.Contains(leaf) || leaf.Contains(t)) || pubTokens.Contains(leaf));
                if (!ok) return;
            }
            dirs.Add(dir);
        }
        TryAdd(app.InstallLocation, derived: false);
        var uninstExe = PathUtil.ExtractExePath(app.UninstallString);
        if (uninstExe != null && !uninstExe.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
            TryAdd(Path.GetDirectoryName(uninstExe), derived: true);
        var iconExe = PathUtil.ExtractExePath(app.DisplayIcon);
        if (iconExe != null) TryAdd(Path.GetDirectoryName(iconExe), derived: true);
        // Uma pasta dentro de outra já listada é redundante.
        return dirs.Where(d => !dirs.Any(o => !ReferenceEquals(o, d) && PathUtil.IsStrictlyUnder(d, o))).ToList();
    }

    /// <summary>
    /// Duas instalações na mesma pasta (ou uma dentro da outra): quem é o dono?
    /// O dono é quem tem a pasta "por fora", ou — se for a mesma pasta — quem tem o nome da pasta.
    /// Em caso de dúvida, o alvo é tratado como componente (mais seguro: a pasta não é removida).
    /// </summary>
    internal static bool TargetOwnsFolder(string targetDir, string otherDir, HashSet<string> targetTokens, HashSet<string> otherTokens)
    {
        if (PathUtil.IsStrictlyUnder(otherDir, targetDir)) return true;
        if (PathUtil.IsStrictlyUnder(targetDir, otherDir)) return false;
        var leaf = MeaningfulLeaf(targetDir);
        bool M(HashSet<string> toks) => leaf.Length >= 3 && toks.Any(t => t.Length >= 3 && (t.Contains(leaf) || leaf.Contains(t)));
        return M(targetTokens) && !M(otherTokens);
    }

    private static void AddExe(Evidence ev, string exePath)
    {
        var file = Path.GetFileName(exePath);
        var t = TextNorm.Compact(Path.GetFileNameWithoutExtension(file));
        if (t.Length >= 4 && !GenericExe.Contains(t) && !t.StartsWith("unins") && !SharedRuntimeRx().IsMatch(file))
        {
            ev.ExeTokens.Add(t);
            ev.ExeFileNames.Add(file);
        }
    }

    public static Evidence Build(InstalledApp app, IReadOnlyList<InstalledApp> all, InstallTrace? trace = null)
    {
        var ev = new Evidence { App = app, Trace = trace };

        foreach (var v in TextNorm.NameVariants(app.Name)) if (v.Length >= 3) ev.NameTokens.Add(v);
        foreach (var v in TextNorm.PublisherVariants(app.Publisher)) ev.PublisherTokens.Add(v);
        if (app.Source == AppSource.Epic && TextNorm.Compact(app.StoreId).Length >= 5) ev.NameTokens.Add(TextNorm.Compact(app.StoreId));
        if (app.ProductCode != null) ev.ProductGuid = app.ProductCode;
        foreach (var w in TextNorm.Words(app.Name))
            if (w.Length >= 6 && !GenericWords.Contains(w) && !NameMatcher.NeverMatch.Contains(w) && !ev.NameTokens.Contains(w)) ev.WordTokens.Add(w);

        // App da Loja: a pasta em WindowsApps é protegida de propósito (quem apaga é o Windows), não é um dado suspeito.
        ev.InstallDirs.AddRange(ResolveInstallDirs(app, app.IsPackaged ? null : ev.Warnings));
        if (app.IsPackaged && app.MainExePath != null) AddExe(ev, app.MainExePath);

        // Programa solto sem pasta própria (um .exe direto em Downloads): o próprio arquivo é a "instalação".
        if (app.IsPortable && ev.InstallDirs.Count == 0 && app.MainExePath != null)
        {
            ev.ExtraFiles.Add(app.MainExePath);
            AddExe(ev, app.MainExePath);
        }
        // Fantasma: os exes não existem mais, mas os nomes servem para achar Prefetch, dumps e relatórios de erro.
        foreach (var exe in app.KnownExePaths) AddExe(ev, exe);

        var others = all.Where(o => !ReferenceEquals(o, app) && o.Id != app.Id)
                        .Select(o => (app: o, dirs: ResolveInstallDirs(o)))
                        .ToList();

        // Dado ruim (ex.: InstallLocation = "C:\Games"): a pasta contém vários outros programas.
        foreach (var d in ev.InstallDirs.ToList())
        {
            var inside = others.Count(x => x.dirs.Any(xd => PathUtil.IsStrictlyUnder(xd, d)));
            if (inside >= 2)
            {
                ev.InstallDirs.Remove(d);
                ev.Warnings.Add(L.F($"A pasta {d} contém vários outros programas e não será tratada como pasta de instalação."));
            }
        }

        // Outros programas — conflitos e relação "programa principal x componente".
        foreach (var (o, dirs) in others)
        {
            var oNameTokens = new HashSet<string>(TextNorm.NameVariants(o.Name).Where(t => t.Length >= 4));
            // Mesmo produto registrado duas vezes (comparando só o NOME): não é "outro" programa.
            if (oNameTokens.Overlaps(ev.NameTokens) && (dirs.Count == 0 || dirs.Any(ev.IsUnderInstallDir) || ev.InstallDirs.Count == 0)) continue;
            var oTokens = new HashSet<string>(oNameTokens);
            foreach (var od in dirs)
            {
                var leaf = MeaningfulLeaf(od);
                if (leaf.Length >= 4) oTokens.Add(leaf);
            }
            // Programa já removido: um programa VIVO com executável de mesmo nome (ex.: versão nova instalada de um jogo que
            // já teve versões antigas) é "dono" desse nome — as sobras com esse nome podem ser dele.
            if (app.IsGhost)
            {
                var exes = dirs.SelectMany(d => PathUtil.Files(d, "*.exe")).ToList();
                if (o.MainExePath != null) exes.Add(o.MainExePath);
                foreach (var exe in exes)
                {
                    var t = TextNorm.Compact(Path.GetFileNameWithoutExtension(exe));
                    if (t.Length >= 4 && !GenericExe.Contains(t) && !t.StartsWith("unins")) oTokens.Add(t);
                }
            }

            bool component = false;
            foreach (var d in ev.InstallDirs.ToList())
            {
                var od = dirs.FirstOrDefault(x => PathUtil.IsUnderOrEqual(x, d) || PathUtil.IsUnderOrEqual(d, x));
                if (od is null) continue;
                if (TargetOwnsFolder(d, od, ev.NameTokens, oNameTokens))
                {
                    component = true;
                    if (!ev.HostedComponents.Contains(o.Name))
                    {
                        ev.HostedComponents.Add(o.Name);
                        ev.Warnings.Add(L.F($"“{o.Name}” é um componente instalado dentro da pasta deste programa e será removido junto com ele."));
                    }
                }
                else if (d.Equals(od, StringComparison.OrdinalIgnoreCase))
                {
                    // Mesma pasta e ela é do outro programa: o alvo é um componente dele.
                    // (Se o alvo tem uma subpasta própria dentro do outro, ela continua sendo do alvo.)
                    ev.HostDirs.Add((d, o.Name));
                    ev.Warnings.Add(L.F($"Este programa está atrelado a “{o.Name}” (o programa principal, em {d}). A pasta e os arquivos do programa principal ficam intactos: só os arquivos deste componente, os caches e as sobras dele serão removidos."));
                }
            }
            var pubs = new HashSet<string>(TextNorm.PublisherVariants(o.Publisher));
            ev.OtherApps.Add(new OtherApp(o.Name, dirs, oTokens, pubs, component));
            if (app.IsGhost && !component && oTokens.Overlaps(ev.NameTokens))
                ev.Warnings.Add(L.F($"Existe um programa instalado com nome parecido: “{o.Name}”. Itens com esse mesmo nome ficam como PERIGOSOS, porque podem ser dele e não do programa que foi removido."));
            if (pubs.Overlaps(ev.PublisherTokens)) ev.PublisherHasOtherApps = true;
        }
        // Componente: a pasta do programa principal deixa de ser "pasta de instalação" deste alvo.
        foreach (var (d, _) in ev.HostDirs) ev.InstallDirs.Remove(d);

        foreach (var d in ev.InstallDirs)
        {
            var leaf = MeaningfulLeaf(d);
            // Nome de pasta genérico (ex.: "Downloads", "Games") não identifica programa nenhum.
            if (leaf.Length >= 3 && !NameMatcher.NeverMatch.Contains(leaf) && !GenericWords.Contains(leaf)) ev.FolderTokens.Add(leaf);
        }

        // Executáveis do programa (até 3 níveis).
        foreach (var d in ev.InstallDirs.Where(Directory.Exists))
        {
            try
            {
                var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var exe in Directory.EnumerateFiles(d, "*.exe", opts).Take(300))
                {
                    // Ignora runtimes embutidos (JRE, redistribuíveis, pré-requisitos).
                    var rel = exe[d.Length..];
                    if (EmbeddedRuntimeRx().IsMatch(rel)) continue;
                    var t = TextNorm.Compact(Path.GetFileNameWithoutExtension(exe));
                    if (t.Length >= 4 && !GenericExe.Contains(t) && !t.StartsWith("unins") && !SharedRuntimeRx().IsMatch(Path.GetFileName(exe)))
                    {
                        ev.ExeTokens.Add(t);
                        ev.ExeFileNames.Add(Path.GetFileName(exe));
                    }
                }
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }

        // Um nome que também é de outro programa não serve como evidência.
        foreach (var o in ev.OtherApps.Where(o => !o.IsComponentOfTarget))
        {
            ev.ExeTokens.ExceptWith(o.Tokens);
            ev.ExeFileNames.RemoveWhere(n => o.Tokens.Contains(TextNorm.Compact(Path.GetFileNameWithoutExtension(n))));
            ev.FolderTokens.RemoveWhere(t => o.Tokens.Contains(t) && !ev.NameTokens.Contains(t));
        }

        if (SharedRuntimeRx().IsMatch(app.Name) || SystemPublishers.Any(p => (app.Publisher ?? "").StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            ev.Warnings.Add(L.T("Este item parece ser um componente do sistema, driver ou runtime compartilhado. Outros programas podem depender dele — remova só se tiver certeza."));
        if (ev.InstallDirs.Count == 0 && ev.HostDirs.Count == 0 && !app.IsPackaged)
            ev.Warnings.Add(L.T("O programa não informa a pasta de instalação; a busca será feita só pelo nome (mais itens ficarão como “Atenção”)."));

        return ev;
    }
}

public static class NameMatcher
{
    /// <summary>Nomes de pastas/chaves que nunca devem ser associados a um programa por nome.</summary>
    public static readonly HashSet<string> NeverMatch = new()
    {
        "microsoft", "windows", "temp", "tmp", "packages", "programs", "commonfiles", "cache", "caches", "crashdumps", "d3dscache",
        "nvidia", "nvidiacorporation", "amd", "ati", "intel", "steam", "epicgames", "epicgameslauncher", "gogcom", "gog", "ubisoft",
        "electronicarts", "eagames", "ea", "origin", "packagecache", "installer", "logs", "log", "desktop", "documents", "mygames",
        "savedgames", "games", "game", "appdata", "local", "roaming", "locallow", "comms", "connecteddevicesplatform", "publishers",
        "squirreltemp", "unity", "unrealengine", "google", "mozilla", "apple", "adobe", "oracle", "java", "python", "nodejs", "npm",
        "data", "config", "settings", "user", "users", "default", "public", "common", "shared", "system", "system32", "bin", "lib",
        "tools", "updates", "update", "downloads", "programdata", "programfiles", "programfilesx86", "start", "startmenu", "menu",
        "virtualstore", "history", "history", "fonts", "assembly", "dotnet", "msbuild", "referenceassemblies", "windowsapps",
        "windowskits", "microsoftsdks", "iconcache", "thumbcache", "inetcache", "crashreports", "crashpad", "webcache", "gpucache",
        "shadercache", "workshop", "content", "steamapps", "client", "launcher", "app", "apps", "software", "classes", "policies",
        "wow6432node", "clients", "valve", "wow", "registeredapplications", "odbc", "khronos", "easyanticheat", "battleye", "obs",
        "package", "plugins", "mods", "saves", "save", "profiles", "profile", "unitytechnologies", "epic", "riotgames", "codex",
    };

    public sealed record Match(int Confidence, string Reason);

    public static Match? MatchName(string leafName, Evidence ev, bool parentIsPublisher)
    {
        var n = TextNorm.Compact(leafName);
        if (n.Length < 3 || NeverMatch.Contains(n)) return null;
        Match? m = null;
        if (ev.FolderTokens.Contains(n)) m = new(85, L.T("Mesmo nome da pasta de instalação"));
        else if (ev.NameTokens.Contains(n)) m = new(80, L.T("Mesmo nome do programa"));
        else if (ev.ExeTokens.Contains(n)) m = new(65, L.T("Mesmo nome de um executável do programa"));
        else
        {
            foreach (var t in ev.NameTokens.Concat(ev.FolderTokens))
            {
                if (t.Length >= 6 && n.Contains(t)) { m = new(50, L.F($"O nome contém “{t}”")); break; }
                if (n.Length >= 6 && t.StartsWith(n) && n.Length >= t.Length * 0.6) { m = new(45, L.T("Nome parecido com o do programa")); break; }
                if (parentIsPublisher && t.Length >= 4 && (n.Contains(t) || (n.Length >= 4 && t.Contains(n)))) { m = new(55, L.T("Nome parecido, dentro da pasta do fabricante")); break; }
            }
        }
        if (m is null && ev.WordTokens.Contains(n)) m = new(55, L.F($"Corresponde à palavra “{leafName}” do nome do programa"));
        if (m != null && parentIsPublisher)
            m = m with { Confidence = Math.Min(95, m.Confidence + 10), Reason = m.Reason + L.T(", dentro da pasta do fabricante") };
        return m;
    }

    public static bool IsPublisher(string leafName, Evidence ev)
    {
        var n = TextNorm.Compact(leafName);
        return n.Length >= 3 && ev.PublisherTokens.Contains(n) && !ev.NameTokens.Contains(n) && n != "microsoft" && n != "microsoftcorporation";
    }
}
