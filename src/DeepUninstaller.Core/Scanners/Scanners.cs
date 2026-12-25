using System.Text.RegularExpressions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Scanners;

public interface IScanner
{
    string Name { get; }
    IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct);
}

internal static class F
{
    public static Finding Dir(string path, FindingCategory cat, int conf, string reason) => Make(FindingKind.Directory, path, null, cat, conf, reason);
    public static Finding File(string path, FindingCategory cat, int conf, string reason) => Make(FindingKind.File, path, null, cat, conf, reason);
    public static Finding Key(string path, int conf, string reason) => Make(FindingKind.RegistryKey, path, null, FindingCategory.Registry, conf, reason);
    public static Finding Value(string path, string? name, int conf, string reason) => Make(FindingKind.RegistryValue, path, name, FindingCategory.Registry, conf, reason);

    public static Finding Make(FindingKind kind, string path, string? value, FindingCategory cat, int conf, string reason)
    {
        var f = new Finding { Kind = kind, Path = path, ValueName = value, Category = cat, Confidence = conf };
        f.Reasons.Add(reason);
        return f;
    }
}

/// <summary>Pastas de instalação e sobras em AppData, ProgramData, Documentos, Program Files etc.</summary>
public sealed class FileSystemScanner : IScanner
{
    public string Name => L.T("Arquivos e pastas");

    private static readonly HashSet<string> NoDescend = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Packages", "Temp", "Windows", "WindowsApps", "Package Cache", "Comms", "ConnectedDevicesPlatform",
        "D3DSCache", "CrashDumps", "NVIDIA", "NVIDIA Corporation", "Steam", "pip", "npm-cache", "Yarn", "node_modules", "dotnet",
        "Docker", "WSL", "assembly", "Installer", "IsolatedStorage", "History", "INetCache",
    };

    private record Root(string Path, FindingCategory Category, bool GameData, bool Shallow = false);

    private static List<Root> Roots() => new()
    {
        new(KnownDirs.Roaming, FindingCategory.UserData, true),
        new(KnownDirs.Local, FindingCategory.UserData, true),
        new(KnownDirs.LocalLow, FindingCategory.UserData, true),
        new(KnownDirs.ProgramData, FindingCategory.UserData, false),
        new(KnownDirs.Documents, FindingCategory.UserData, true),
        new(KnownDirs.SavedGames, FindingCategory.UserData, true),
        new(KnownDirs.PublicDocuments, FindingCategory.UserData, true),
        new(KnownDirs.ProgramFiles, FindingCategory.Leftovers, false),
        new(KnownDirs.ProgramFilesX86, FindingCategory.Leftovers, false),
        new(KnownDirs.LocalPrograms, FindingCategory.Leftovers, false),
        new(KnownDirs.CommonFiles, FindingCategory.Leftovers, false),
        new(KnownDirs.CommonFilesX86, FindingCategory.Leftovers, false),
        new(KnownDirs.StartMenuPrograms, FindingCategory.Shortcuts, false),
        new(KnownDirs.CommonStartMenuPrograms, FindingCategory.Shortcuts, false),
        new(KnownDirs.Temp, FindingCategory.Leftovers, false),
        new(KnownDirs.UserProfile, FindingCategory.UserData, true, Shallow: true), // ex.: C:\Users\x\Zomboid, .minecraft
    };

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        var results = new List<Finding>();
        foreach (var d in ev.InstallDirs.Where(Directory.Exists))
            results.Add(F.Dir(d, FindingCategory.InstallFolder, 100, L.T("Pasta de instalação do programa")));

        foreach (var root in Roots().Where(r => Directory.Exists(r.Path)).DistinctBy(r => r.Path.ToLowerInvariant()))
        {
            ct.ThrowIfCancellationRequested();
            // Programa já removido pode ter deixado saves/configurações: trata como "Saves" (pergunta e oferece backup).
            var cat = root.GameData && (ev.App.IsGame || ev.App.IsGhost) ? FindingCategory.Saves : root.Category;
            foreach (var d1 in PathUtil.Dirs(root.Path))
            {
                if (ev.IsUnderInstallDir(d1)) continue;
                var leaf1 = PathUtil.Leaf(d1);
                var isPub = NameMatcher.IsPublisher(leaf1, ev);
                var m1 = isPub ? null : NameMatcher.MatchName(leaf1, ev, false);
                if (m1 != null) { results.Add(F.Dir(d1, cat, m1.Confidence, m1.Reason)); continue; }
                if (root.Shallow || NoDescend.Contains(leaf1)) continue;
                int minChild = 100;

                int matched = 0;
                var children = PathUtil.Dirs(d1).ToList();
                foreach (var d2 in children)
                {
                    if (ev.IsUnderInstallDir(d2)) { matched++; continue; }
                    var m2 = NameMatcher.MatchName(PathUtil.Leaf(d2), ev, isPub);
                    if (m2 == null) continue;
                    matched++;
                    minChild = Math.Min(minChild, m2.Confidence);
                    results.Add(F.Dir(d2, cat, m2.Confidence, m2.Reason));
                }
                if (isPub && matched > 0 && PathUtil.EntryCount(d1) == matched)
                {
                    // Nunca mais "certa" do que o conteúdo menos certo dela.
                    var f = F.Dir(d1, cat, Math.Min(minChild, ev.PublisherHasOtherApps ? 60 : 80), L.T("Pasta do fabricante que ficaria vazia"));
                    f.IsPublisherFolder = true;
                    results.Add(f);
                }
            }
            // Arquivos soltos (.lnk no Menu Iniciar, .ini/.log com o nome do app)
            if (root.Shallow) continue;
            foreach (var file in PathUtil.Files(root.Path))
            {
                var m = NameMatcher.MatchName(Path.GetFileNameWithoutExtension(file), ev, false);
                if (m != null && m.Confidence >= 65) results.Add(F.File(file, cat, m.Confidence, m.Reason));
            }
        }
        return results;
    }
}

/// <summary>Registro: chaves com o nome do programa, App Paths, Run, MUICache, COM, Firewall, MSI etc.</summary>
public sealed class RegistryScanner : IScanner
{
    public string Name => L.T("Registro");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        var r = new List<Finding>();
        var app = ev.App;

        // Entrada de desinstalação do próprio programa
        if (app.UninstallKeyPath != null && RegUtil.Exists(app.UninstallKeyPath))
            r.Add(F.Key(app.UninstallKeyPath, 100, L.T("Entrada de desinstalação do programa")));

        // Outras entradas de desinstalação apontando para a pasta do programa
        foreach (var root in UninstallRoots.All)
            foreach (var sub in RegUtil.SubKeys(root))
            {
                var p = RegUtil.Combine(root, sub);
                if (p.Equals(app.UninstallKeyPath, StringComparison.OrdinalIgnoreCase)) continue;
                using var k = RegUtil.Open(p);
                var loc = PathUtil.Normalize(RegUtil.GetString(k, "InstallLocation"));
                if (loc != null && ev.InstallDirs.Any(d => PathUtil.IsUnderOrEqual(loc, d)))
                {
                    var f = F.Key(p, 90, L.T("Outra entrada de desinstalação dentro da pasta do programa"));
                    f.CautionNote = L.F($"Pertence a “{RegUtil.GetString(k, "DisplayName") ?? sub}”, instalado dentro da mesma pasta");
                    r.Add(f);
                }
            }

        // Chaves com o nome do programa/fabricante
        foreach (var root in new[] { @"HKCU\Software", @"HKLM\SOFTWARE", @"HKLM\SOFTWARE\WOW6432Node", @"HKCU\Software\WOW6432Node" })
        {
            ct.ThrowIfCancellationRequested();
            foreach (var k1 in RegUtil.SubKeys(root))
            {
                var p1 = RegUtil.Combine(root, k1);
                var isPub = NameMatcher.IsPublisher(k1, ev);
                var m1 = isPub ? null : NameMatcher.MatchName(k1, ev, false);
                if (m1 != null) { r.Add(F.Key(p1, m1.Confidence, m1.Reason)); continue; }
                if (NameMatcher.NeverMatch.Contains(TextNorm.Compact(k1)) && !isPub) continue;
                var subs = RegUtil.SubKeys(p1);
                int matched = 0, minChild = 100;
                foreach (var k2 in subs)
                {
                    var m2 = NameMatcher.MatchName(k2, ev, isPub);
                    if (m2 == null) continue;
                    matched++;
                    minChild = Math.Min(minChild, m2.Confidence);
                    r.Add(F.Key(RegUtil.Combine(p1, k2), m2.Confidence, m2.Reason));
                }
                if (isPub && matched > 0 && matched == subs.Length)
                {
                    using var pk = RegUtil.Open(p1);
                    if ((pk?.ValueCount ?? 1) == 0)
                    {
                        var f = F.Key(p1, Math.Min(minChild, ev.PublisherHasOtherApps ? 60 : 80), L.T("Chave do fabricante que ficaria vazia"));
                        f.IsPublisherFolder = true;
                        r.Add(f);
                    }
                }
            }
        }

        // Programa solto sem pasta própria (só um .exe): o arquivo dele (ExtraFiles) também aparece na inicialização, no firewall e no MUICache.
        if (ev.InstallDirs.Count > 0 || ev.ExtraFiles.Count > 0) ScanReferences(ev, r, ct);
        ScanStartupApproved(ev, r);
        ScanPath(ev, r);
        ScanMsi(ev, r);
        return r;
    }

    private static void ScanReferences(Evidence ev, List<Finding> r, CancellationToken ct)
    {
        // App Paths
        foreach (var root in new[] { @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths", @"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths" })
            foreach (var sub in RegUtil.SubKeys(root))
            {
                var p = RegUtil.Combine(root, sub);
                using var k = RegUtil.Open(p);
                if (ev.References(RegUtil.GetString(k, null)) || ev.References(RegUtil.GetString(k, "Path")))
                    r.Add(F.Key(p, 95, L.T("Atalho de execução (App Paths) para o programa")));
            }

        var valueRoots = ValueRoots;
        foreach (var (key, byName, label) in valueRoots)
        {
            ct.ThrowIfCancellationRequested();
            using var k = RegUtil.Open(key);
            if (k is null) continue;
            string[] names;
            try { names = k.GetValueNames(); } catch { continue; }
            foreach (var n in names)
            {
                string? data = null;
                try { data = k.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString(); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
                bool hit = byName ? ev.References(n) : ev.References(data);
                if (!hit && !byName && key.Contains("Run", StringComparison.Ordinal))
                {
                    // Run com o nome do app no nome do valor
                    var nn = TextNorm.Compact(n);
                    if (ev.NameTokens.Contains(nn) || ev.FolderTokens.Contains(nn)) { r.Add(F.Value(key, n, 70, label + L.T(" com o nome do programa"))); continue; }
                }
                if (!hit) continue;
                var f = F.Value(key, n, 95, label);
                if (key.Contains("SharedDLLs") && k.GetValue(n) is int count && count > 1)
                    f.CautionNote = L.F($"DLL compartilhada: o Windows registra {count} programas usando este arquivo");
                r.Add(f);
            }
        }
        ScanClasses(ev, r, ct);
        ScanContextMenus(ev, r, ct);
    }

    private const string ApprovedRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    /// <summary>
    /// Estado "habilitado/desabilitado" da inicialização (o que o Gerenciador de Tarefas mostra), do usuário e de TODOS os usuários.
    /// O valor guarda só o nome da entrada: casa pelo item de inicialização correspondente ou, se ele já sumiu, pelo nome do programa.
    /// </summary>
    private static void ScanStartupApproved(Evidence ev, List<Finding> r)
    {
        var sources = Processes.ProcessBlocker.ReadStartupSources();
        foreach (var hive in new[] { "HKCU", "HKLM" })
            foreach (var sub in new[] { "Run", "Run32", "StartupFolder" })
            {
                var key = $@"{hive}\{ApprovedRoot}\{sub}";
                using var k = RegUtil.Open(key);
                if (k is null) continue;
                string[] names;
                try { names = k.GetValueNames(); } catch { continue; }
                foreach (var n in names)
                {
                    var src = sources.FirstOrDefault(s => s.ApprovedKey.Equals(key, StringComparison.OrdinalIgnoreCase) && s.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
                    if (src != null)
                    {
                        if (ev.References(src.Exe)) r.Add(F.Value(key, n, 95, L.T("Estado de inicialização (Gerenciador de Tarefas)")));
                        continue;   // a entrada é de outro programa, mesmo que o nome pareça
                    }
                    var nn = TextNorm.Compact(sub == "StartupFolder" ? Path.GetFileNameWithoutExtension(n) : n);
                    if (nn.Length >= 4 && (ev.NameTokens.Contains(nn) || ev.FolderTokens.Contains(nn)))
                        r.Add(F.Value(key, n, 85, L.T("Estado de inicialização que sobrou, com o nome do programa")));
                }
            }
    }

    /// <summary>Pastas do programa que ficaram na variável PATH (do sistema e do usuário).</summary>
    private static void ScanPath(Evidence ev, List<Finding> r)
    {
        if (ev.InstallDirs.Count == 0) return;
        foreach (var (key, label) in new[] { (PathVariable.MachineKey, L.T("do sistema")), (PathVariable.UserKey, L.T("do usuário")) })
            foreach (var entry in PathVariable.Entries(key).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var dir = PathUtil.Normalize(entry);
                if (dir != null && ev.IsUnderInstallDir(dir))
                    r.Add(F.Make(FindingKind.PathEntry, key, entry, FindingCategory.Registry, 95, L.F($"Pasta do programa na variável PATH {label}")));
            }
    }

    private static readonly string[] ShellHosts = { "*", "AllFilesystemObjects", "Directory", @"Directory\Background", "DesktopBackground", "Drive", "Folder", "lnkfile", "exefile" };
    private static readonly string[] ShellExKinds = { "ContextMenuHandlers", "PropertySheetHandlers", "DragDropHandlers", "CopyHookHandlers" };

    /// <summary>Itens que o programa pôs no menu do botão direito: comandos (shell) e extensões (shellex).</summary>
    private static void ScanContextMenus(Evidence ev, List<Finding> r, CancellationToken ct)
    {
        foreach (var classes in new[] { @"HKLM\SOFTWARE\Classes", @"HKCU\Software\Classes" })
        {
            ct.ThrowIfCancellationRequested();
            var hosts = ShellHosts.Concat(RegUtil.SubKeys(classes + @"\SystemFileAssociations").Select(x => @"SystemFileAssociations\" + x))
                .Concat(RegUtil.SubKeys(classes).Where(x => x.StartsWith('.')));
            foreach (var host in hosts)
            {
                var shell = $@"{classes}\{host}\shell";
                foreach (var verb in RegUtil.SubKeys(shell))
                {
                    var p = $@"{shell}\{verb}";
                    if (ev.References(RegUtil.GetString(p + @"\command", null)) || ev.References(RegUtil.GetString(p, "Icon")))
                        r.Add(F.Key(p, 95, L.T("Item do menu de contexto (botão direito)")));
                }
                foreach (var kind in ShellExKinds)
                {
                    var root = $@"{classes}\{host}\shellex\{kind}";
                    foreach (var h in RegUtil.SubKeys(root))
                    {
                        // O CLSID está no valor padrão ou é o próprio nome da subchave.
                        var clsid = RegUtil.GetString($@"{root}\{h}", null);
                        if (string.IsNullOrWhiteSpace(clsid) || !clsid.StartsWith('{')) clsid = h;
                        if (!clsid.StartsWith('{') || !ClsidBelongs(ev, clsid)) continue;
                        r.Add(F.Key($@"{root}\{h}", 95, L.T("Extensão do menu de contexto (botão direito)")));
                    }
                }
            }
        }
        // Lista de extensões do Explorer aprovadas: o nome do valor é o CLSID.
        const string approved = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";
        using var ak = RegUtil.Open(approved);
        if (ak is null) return;
        var mine = r.Where(f => f.Kind == FindingKind.RegistryKey && f.Path.Contains(@"\CLSID\{", StringComparison.OrdinalIgnoreCase))
            .Select(f => PathUtil.Leaf(f.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var n in ak.GetValueNames().Where(mine.Contains))
            r.Add(F.Value(approved, n, 95, L.T("Extensão do Explorer registrada pelo programa")));
    }

    private static bool ClsidBelongs(Evidence ev, string clsid) =>
        new[] { @"HKLM\SOFTWARE\Classes", @"HKCU\Software\Classes", @"HKLM\SOFTWARE\WOW6432Node\Classes" }.Any(c =>
            ev.References(RegUtil.GetString($@"{c}\CLSID\{clsid}\InprocServer32", null)) || ev.References(RegUtil.GetString($@"{c}\CLSID\{clsid}\LocalServer32", null)));

    /// <summary>Valores que apontam para a pasta de um programa (Run, MUICache, compatibilidade, firewall, Installer\Folders, SharedDLLs).
    /// byName = o caminho está no NOME do valor; senão, nos dados.</summary>
    public static readonly (string key, bool byName, string label)[] ValueRoots =
        {
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", false, L.T("Inicialização automática")),
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce", false, L.T("Inicialização automática")),
            (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false, L.T("Inicialização automática")),
            (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", false, L.T("Inicialização automática")),
            (@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", false, L.T("Inicialização automática")),
            (@"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache", true, L.T("Cache de nomes do Explorer (MUICache)")),
            (@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store", true, L.T("Histórico de compatibilidade")),
            (@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", true, L.T("Modo de compatibilidade")),
            (@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", true, L.T("Modo de compatibilidade")),
            (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Folders", true, L.T("Pasta registrada pelo Windows Installer")),
            (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", true, L.T("DLL compartilhada registrada")),
            (@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\SharedDLLs", true, L.T("DLL compartilhada registrada")),
            (@"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", false, L.T("Regra do Firewall do Windows")),
            (@"HKCU\Software\Microsoft\DirectInput", true, L.T("Cache do DirectInput")),
            (@"HKCU\Software\Microsoft\Direct3D\Shims\MaximizedWindowedMode", true, L.T("Ajuste do Direct3D")),
            (@"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", true, L.T("Preferência de GPU do Windows")),
        };

    private static void ScanClasses(Evidence ev, List<Finding> r, CancellationToken ct)
    {
        // COM / tipos de arquivo
        foreach (var classes in new[] { @"HKLM\SOFTWARE\Classes", @"HKCU\Software\Classes", @"HKLM\SOFTWARE\WOW6432Node\Classes" })
        {
            ct.ThrowIfCancellationRequested();
            foreach (var clsid in RegUtil.SubKeys(classes + @"\CLSID"))
            {
                var p = $@"{classes}\CLSID\{clsid}";
                if (ev.References(RegUtil.GetString(p + @"\InprocServer32", null)) || ev.References(RegUtil.GetString(p + @"\LocalServer32", null)))
                    r.Add(F.Key(p, 95, L.T("Componente COM registrado pelo programa")));
            }
            foreach (var tl in RegUtil.SubKeys(classes + @"\TypeLib"))
            {
                var p = $@"{classes}\TypeLib\{tl}";
                bool hit = false;
                foreach (var ver in RegUtil.SubKeys(p))
                {
                    foreach (var lcid in RegUtil.SubKeys($@"{p}\{ver}"))
                        foreach (var plat in new[] { "win32", "win64" })
                            if (ev.References(RegUtil.GetString($@"{p}\{ver}\{lcid}\{plat}", null))) hit = true;
                    if (hit) break;
                }
                if (hit) r.Add(F.Key(p, 90, L.T("Biblioteca de tipos (TypeLib) do programa")));
            }
            foreach (var prog in RegUtil.SubKeys(classes))
            {
                // "*", "Directory", "exefile"...: são do Windows. Neles só saem os itens que o programa acrescentou (ScanContextMenus).
                if (ShellHosts.Contains(prog, StringComparer.OrdinalIgnoreCase)) continue;
                if (prog.StartsWith('.') || prog is "CLSID" or "TypeLib" or "Interface" or "AppID" or "Installer" or "WOW6432Node" or "Local Settings") continue;
                var p = $@"{classes}\{prog}";
                if (ev.References(RegUtil.GetString(p + @"\shell\open\command", null)) || ev.References(RegUtil.GetString(p + @"\DefaultIcon", null)))
                    r.Add(F.Key(p, 90, L.T("Tipo de arquivo/protocolo associado ao programa")));
            }
            foreach (var exe in RegUtil.SubKeys(classes + @"\Applications"))
            {
                var p = $@"{classes}\Applications\{exe}";
                if (ev.References(RegUtil.GetString(p + @"\shell\open\command", null)))
                    r.Add(F.Key(p, 90, L.T("Registro em “Abrir com”")));
            }
        }
    }

    private static void ScanMsi(Evidence ev, List<Finding> r)
    {
        var packed = RegUtil.PackGuid(ev.ProductGuid);
        if (packed is null) return;
        foreach (var p in new[]
        {
            $@"HKLM\SOFTWARE\Classes\Installer\Products\{packed}",
            $@"HKLM\SOFTWARE\Classes\Installer\Features\{packed}",
            $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products\{packed}",
            $@"HKCU\Software\Microsoft\Installer\Products\{packed}",
            $@"HKCU\Software\Microsoft\Installer\Features\{packed}",
        })
        {
            if (!RegUtil.Exists(p)) continue;
            var f = F.Key(p, 95, L.T("Registro do Windows Installer (MSI) para este produto"));
            f.CautionNote = L.T("Só remova se o desinstalador oficial falhou — senão o próprio MSI apaga isto");
            r.Add(f);
        }
    }
}

/// <summary>Serviços e drivers cujo executável fica na pasta do programa.</summary>
public sealed class ServiceScanner : IScanner
{
    public string Name => L.T("Serviços");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        const string root = @"HKLM\SYSTEM\CurrentControlSet\Services";
        foreach (var svc in RegUtil.SubKeys(root))
        {
            using var k = RegUtil.Open(RegUtil.Combine(root, svc));
            var image = RegUtil.GetString(k, "ImagePath");
            var display = RegUtil.GetString(k, "DisplayName") ?? svc;
            bool byPath = ev.References(image);
            var nameTok = TextNorm.Compact(svc);
            bool byName = !byPath && (ev.NameTokens.Contains(nameTok) || ev.FolderTokens.Contains(nameTok)) && nameTok.Length >= 5;
            if (!byPath && !byName) continue;
            var f = F.Make(FindingKind.Service, svc, null, FindingCategory.Services, byPath ? 95 : 60,
                $"{(byPath ? L.T("Serviço instalado pelo programa") : L.T("Serviço com o nome do programa"))}: {display} ({image})");
            if (k?.GetValue("Type") is int type && (type & 0x3) != 0)
                f.CautionNote = L.T("É um driver — remover pode exigir reinicialização");
            yield return f;
        }
    }
}

/// <summary>Tarefas agendadas que executam algo da pasta do programa.</summary>
public sealed class TaskScanner : IScanner
{
    public string Name => L.T("Tarefas agendadas");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        var dir = KnownDirs.TasksDir;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir, "*", PathUtil.Deep).ToList(); }
        catch { yield break; }
        foreach (var file in files)
        {
            if (file.Contains(@"\Tasks\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
            string text;
            try { text = File.ReadAllText(file); } catch { continue; }
            var name = file[dir.Length..];
            bool byPath = ev.References(text);
            var tok = TextNorm.Compact(Path.GetFileName(file));
            bool byName = !byPath && ev.NameTokens.Concat(ev.FolderTokens).Any(t => t.Length >= 5 && tok.Contains(t));
            if (byPath || byName)
                yield return F.Make(FindingKind.ScheduledTask, name, null, FindingCategory.Tasks, byPath ? 95 : 55,
                    byPath ? L.T("Tarefa agendada que executa o programa") : L.T("Tarefa agendada com o nome do programa"));
        }
    }
}

/// <summary>Atalhos (.lnk/.url) na Área de Trabalho, Menu Iniciar e barra de tarefas.</summary>
public sealed partial class ShortcutScanner : IScanner
{
    public string Name => L.T("Atalhos");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        var results = new List<Finding>();
        var dirs = new[] { KnownDirs.Desktop, KnownDirs.PublicDesktop, KnownDirs.StartMenuPrograms, KnownDirs.CommonStartMenuPrograms, KnownDirs.TaskbarPins };
        dynamic? shell = null;
        try { shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        var steamRx = ev.App.Source == AppSource.Steam ? new Regex($@"steam://(rungameid|run|launch)/{ev.App.StoreId}(?!\d)", RegexOptions.IgnoreCase) : null;

        foreach (var d in dirs.Where(Directory.Exists))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(d, "*.*", PathUtil.Deep).Where(f => f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".url", StringComparison.OrdinalIgnoreCase)).ToList(); }
            catch { continue; }
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                string? target = null;
                if (file.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                {
                    try { target = File.ReadAllText(file); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
                }
                else if (shell != null)
                {
                    try { var sc = shell.CreateShortcut(file); target = (string)sc.TargetPath + " " + (string)sc.Arguments; } catch (Exception swallowed) { Log.Swallowed(swallowed); }
                }
                var tok = TextNorm.Compact(Path.GetFileNameWithoutExtension(file));
                var isWebLink = file.EndsWith(".url", StringComparison.OrdinalIgnoreCase) && target != null
                                && System.Text.RegularExpressions.Regex.IsMatch(target, @"URL=https?://", RegexOptions.IgnoreCase);
                if (ev.References(target)) results.Add(F.File(file, FindingCategory.Shortcuts, 95, L.T("Atalho que abre o programa")));
                else if (steamRx != null && target != null && steamRx.IsMatch(target)) results.Add(F.File(file, FindingCategory.Shortcuts, 95, L.T("Atalho da Steam para este jogo")));
                else if (ev.App.Source == AppSource.Epic && target != null && target.Contains($"/apps/{ev.App.StoreId}?", StringComparison.OrdinalIgnoreCase))
                    results.Add(F.File(file, FindingCategory.Shortcuts, 95, L.T("Atalho da Epic para este jogo")));
                else if (!isWebLink && (ev.NameTokens.Contains(tok) || ev.FolderTokens.Contains(tok)))
                    results.Add(F.File(file, FindingCategory.Shortcuts, 70, L.T("Atalho com o nome do programa")));
            }
        }
        return results;
    }
}

/// <summary>Conteúdo que as lojas guardam fora da pasta do jogo: Workshop, shader cache, userdata, manifests.</summary>
public sealed class StoreExtrasScanner : IScanner
{
    public string Name => L.T("Conteúdo da loja");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        var app = ev.App;
        var r = new List<Finding>();
        switch (app.Source)
        {
            case AppSource.Steam when app.StoreId != null: Steam(app.StoreId, r); break;
            case AppSource.Epic: Epic(app, r); break;
            case AppSource.Gog when app.StoreId != null:
                var gk = $@"HKLM\SOFTWARE\WOW6432Node\GOG.com\Games\{app.StoreId}";
                if (RegUtil.Exists(gk)) r.Add(F.Key(gk, 100, L.T("Registro do jogo na GOG")));
                break;
            case AppSource.Ubisoft when app.StoreId != null: Ubisoft(app.StoreId, r); break;
            case AppSource.Loja or AppSource.Xbox when app.StoreId != null: Packaged(app, r); break;
        }
        return r;
    }

    private static void Steam(string id, List<Finding> r)
    {
        foreach (var lib in SteamLocator.Libraries())
        {
            var sa = Path.Combine(lib, "steamapps");
            void D(string rel, FindingCategory c, string why) { var p = Path.Combine(sa, rel); if (Directory.Exists(p)) r.Add(F.Dir(p, c, 100, why)); }
            void Fi(string rel, FindingCategory c, string why, string? caution = null)
            {
                var p = Path.Combine(sa, rel);
                if (!System.IO.File.Exists(p)) return;
                var f = F.File(p, c, 100, why); f.CautionNote = caution; r.Add(f);
            }
            D($@"workshop\content\{id}", FindingCategory.StoreContent, L.T("Itens da Oficina (Workshop) / mods baixados"));
            D($@"workshop\downloads\{id}", FindingCategory.StoreContent, L.T("Downloads pendentes da Oficina"));
            D($@"workshop\temp\{id}", FindingCategory.StoreContent, L.T("Temporários da Oficina"));
            Fi($@"workshop\appworkshop_{id}.acf", FindingCategory.StoreContent, L.T("Índice da Oficina deste jogo"));
            D($@"shadercache\{id}", FindingCategory.StoreContent, L.T("Cache de shaders"));
            D($@"compatdata\{id}", FindingCategory.StoreContent, L.T("Dados de compatibilidade (Proton)"));
            D($@"downloading\{id}", FindingCategory.StoreContent, L.T("Download/atualização incompleta"));
            D($@"temp\{id}", FindingCategory.StoreContent, L.T("Temporários da Steam"));
            foreach (var patch in PathUtil.Files(Path.Combine(sa, "downloading"), $"state_{id}_*"))
                r.Add(F.File(patch, FindingCategory.StoreContent, 100, L.T("Estado de atualização incompleta")));
            Fi($"appmanifest_{id}.acf", FindingCategory.StoreContent, L.T("Manifesto do jogo na Steam"),
                L.T("Feche a Steam antes; normalmente a própria Steam apaga este arquivo ao desinstalar"));
        }

        var root = SteamLocator.SteamRoot();
        if (root is null) return;
        foreach (var user in PathUtil.Dirs(Path.Combine(root, "userdata")))
        {
            var p = Path.Combine(user, id);
            if (Directory.Exists(p)) r.Add(F.Dir(p, FindingCategory.Saves, 100, L.F($"Saves na nuvem e configurações locais da Steam (usuário {PathUtil.Leaf(user)})")));
        }
        var stats = Path.Combine(root, "appcache", "stats");
        foreach (var f in PathUtil.Files(stats, $"UserGameStats_*_{id}.bin").Concat(PathUtil.Files(stats, $"UserGameStatsSchema_{id}.bin")))
            r.Add(F.File(f, FindingCategory.StoreContent, 100, L.T("Estatísticas/conquistas em cache")));

        var key = $@"HKCU\Software\Valve\Steam\Apps\{id}";
        if (RegUtil.Exists(key)) r.Add(F.Key(key, 95, L.T("Registro do jogo na Steam")));
    }

    /// <summary>App da Microsoft Store / jogo do Xbox: dados em Local\Packages\Família e a pasta XboxGames, se o Windows deixou para trás.</summary>
    private static void Packaged(InstalledApp app, List<Finding> r)
    {
        var data = Path.Combine(KnownDirs.Local, "Packages", app.StoreId!);
        if (Directory.Exists(data))
            r.Add(F.Dir(data, app.IsGame ? FindingCategory.Saves : FindingCategory.UserData, 100, L.T("Dados do app da Microsoft Store")));
        var bg = $@"HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\{app.StoreId}";
        if (RegUtil.Exists(bg)) r.Add(F.Key(bg, 100, L.T("Permissão de segundo plano do app")));
        // X:\XboxGames\Nome\Content -> a pasta do jogo é a "Nome".
        if (app.InstallLocation is { } loc && loc.Contains(@"\XboxGames\", StringComparison.OrdinalIgnoreCase))
        {
            var game = PathUtil.Leaf(loc).Equals("Content", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(loc) : loc;
            if (game != null && Directory.Exists(game) && !PathUtil.Leaf(game).Equals("XboxGames", StringComparison.OrdinalIgnoreCase))
                r.Add(F.Dir(game, FindingCategory.InstallFolder, 100, L.T("Pasta do jogo do Xbox")));
        }
    }

    private static void Epic(InstalledApp app, List<Finding> r)
    {
        if (app.ManifestPath != null && System.IO.File.Exists(app.ManifestPath))
        {
            var f = F.File(app.ManifestPath, FindingCategory.StoreContent, 100, L.T("Manifesto do jogo na Epic"));
            f.CautionNote = L.T("Feche o Epic Games Launcher antes de remover");
            r.Add(f);
        }
        var dat = EpicInventory.LauncherInstalledDat;
        if (app.StoreId != null && System.IO.File.Exists(dat))
        {
            try
            {
                var text = System.IO.File.ReadAllText(dat);
                if (text.Contains($"\"{app.StoreId}\"", StringComparison.OrdinalIgnoreCase))
                    r.Add(F.Make(FindingKind.LauncherEntry, dat, app.StoreId, FindingCategory.StoreContent, 100, L.T("Registro do jogo na lista de instalados da Epic")));
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
    }

    private static void Ubisoft(string id, List<Finding> r)
    {
        var key = $@"HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\{id}";
        if (RegUtil.Exists(key)) r.Add(F.Key(key, 100, L.T("Registro do jogo no Ubisoft Connect")));
        var ubi = PathUtil.Normalize(RegUtil.GetString(@"HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher", "InstallDir"));
        if (ubi is null) return;
        foreach (var user in PathUtil.Dirs(Path.Combine(ubi, "savegames")))
        {
            var p = Path.Combine(user, id);
            if (Directory.Exists(p)) r.Add(F.Dir(p, FindingCategory.Saves, 100, L.T("Saves do Ubisoft Connect")));
        }
    }
}

/// <summary>Itens criados durante uma instalação monitorada.</summary>
public sealed class TraceScanner : IScanner
{
    public string Name => L.T("Rastro de instalação");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        if (ev.Trace is null) yield break;
        foreach (var item in ev.Trace.Items)
        {
            bool exists = item.Kind switch
            {
                FindingKind.Directory => Directory.Exists(item.Path),
                FindingKind.File => System.IO.File.Exists(item.Path),
                FindingKind.RegistryKey => RegUtil.Exists(item.Path),
                FindingKind.RegistryValue => ValueExists(item.Path, item.ValueName),
                FindingKind.Service => RegUtil.Exists($@"HKLM\SYSTEM\CurrentControlSet\Services\{item.Path}"),
                FindingKind.ScheduledTask => System.IO.File.Exists(KnownDirs.TasksDir + item.Path),
                _ => false
            };
            if (!exists) continue;
            var cat = item.Kind switch
            {
                FindingKind.RegistryKey or FindingKind.RegistryValue => FindingCategory.Registry,
                FindingKind.Service => FindingCategory.Services,
                FindingKind.ScheduledTask => FindingCategory.Tasks,
                _ when ev.IsUnderInstallDir(item.Path) => FindingCategory.InstallFolder,
                _ when item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) => FindingCategory.Shortcuts,
                _ => FindingCategory.UserData
            };
            yield return F.Make(item.Kind, item.Path, item.ValueName, cat, 100, L.F($"Criado durante a instalação monitorada (“{ev.Trace.Name}”)"));
        }
    }

    private static bool ValueExists(string key, string? name)
    {
        using var k = RegUtil.Open(key);
        try { return k?.GetValueNames().Contains(name ?? "", StringComparer.OrdinalIgnoreCase) == true; } catch { return false; }
    }
}

/// <summary>
/// Quando o alvo é um componente (plugin/addon) dentro da pasta de outro programa:
/// acha só os arquivos/pastas do componente lá dentro, sem tocar no programa principal.
/// </summary>
public sealed class HostedComponentScanner : IScanner
{
    public string Name => L.T("Arquivos do componente");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        var results = new List<Finding>();
        foreach (var (dir, host) in ev.HostDirs)
        {
            var hostTokens = TextNorm.NameVariants(host).ToHashSet();
            var tokens = ev.NameTokens.Concat(ev.PublisherTokens)
                .Where(t => t.Length >= 6 && !hostTokens.Any(h => h.Contains(t)))
                .Distinct().ToList();
            if (tokens.Count == 0 || !Directory.Exists(dir)) continue;

            var stack = new Stack<(string path, int depth)>();
            stack.Push((dir, 0));
            int visited = 0;
            while (stack.Count > 0 && visited < 30000)
            {
                ct.ThrowIfCancellationRequested();
                var (p, depth) = stack.Pop();
                foreach (var d in PathUtil.Dirs(p))
                {
                    visited++;
                    var n = TextNorm.Compact(PathUtil.Leaf(d));
                    if (tokens.Any(n.Contains)) { results.Add(Comp(F.Dir(d, FindingCategory.InstallFolder, 90, L.F($"Pasta do componente dentro de “{host}”")))); continue; }
                    if (depth < 5) stack.Push((d, depth + 1));
                }
                foreach (var file in PathUtil.Files(p))
                {
                    visited++;
                    var n = TextNorm.Compact(Path.GetFileNameWithoutExtension(file));
                    if (tokens.Any(n.Contains)) results.Add(Comp(F.File(file, FindingCategory.InstallFolder, 90, L.F($"Arquivo do componente dentro de “{host}”"))));
                }
            }
        }
        return results;
    }

    private static Finding Comp(Finding f) { f.IsComponentFile = true; return f; }
}

/// <summary>Caches do Windows ligados aos executáveis do programa: Prefetch, dumps de erro, relatórios do WER.</summary>
public sealed class CacheScanner : IScanner
{
    public string Name => L.T("Caches do Windows");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        var results = new List<Finding>();
        if (ev.ExeFileNames.Count == 0) return results;
        var exes = ev.ExeFileNames.ToList();

        // Prefetch: NOMEDOEXE.EXE-1A2B3C4D.pf (o Windows corta o nome em 29 caracteres)
        foreach (var pf in PathUtil.Files(Path.Combine(KnownDirs.Windows, "Prefetch"), "*.pf"))
        {
            var name = Path.GetFileNameWithoutExtension(pf);
            var dash = name.LastIndexOf('-');
            if (dash <= 0) continue;
            var exe = name[..dash];
            if (exes.Any(e => e.Equals(exe, StringComparison.OrdinalIgnoreCase) || (exe.Length == 29 && e.StartsWith(exe, StringComparison.OrdinalIgnoreCase))))
                results.Add(F.File(pf, FindingCategory.Caches, 90, L.T("Cache de inicialização do Windows (Prefetch) — recriado sozinho se necessário")));
        }

        // Dumps de travamento: exe.PID.dmp
        foreach (var dmp in PathUtil.Files(Path.Combine(KnownDirs.Local, "CrashDumps"), "*.dmp"))
        {
            var fn = Path.GetFileName(dmp);
            if (exes.Any(e => fn.StartsWith(e + ".", StringComparison.OrdinalIgnoreCase)))
                results.Add(F.File(dmp, FindingCategory.Caches, 95, L.T("Dump de travamento do programa")));
        }

        // Relatórios de erro (WER): AppCrash_exe_hash..., AppHang_exe_...
        foreach (var root in new[] { Path.Combine(KnownDirs.ProgramData, @"Microsoft\Windows\WER"), Path.Combine(KnownDirs.Local, @"Microsoft\Windows\WER") })
            foreach (var bucket in new[] { "ReportArchive", "ReportQueue" })
                foreach (var d in PathUtil.Dirs(Path.Combine(root, bucket)))
                {
                    var parts = PathUtil.Leaf(d).Split('_');
                    if (parts.Length < 3) continue;
                    var exe = parts[1];
                    if (exes.Any(e => e.Equals(exe, StringComparison.OrdinalIgnoreCase) || (exe.Length >= 10 && e.StartsWith(exe, StringComparison.OrdinalIgnoreCase))))
                        results.Add(F.Dir(d, FindingCategory.Caches, 90, L.T("Relatório de erro do Windows sobre o programa")));
                }
        return results;
    }
}

/// <summary>Programa solto sem pasta própria (um .exe direto em Downloads): o próprio arquivo é o que se remove.</summary>
public sealed class PortableScanner : IScanner
{
    public string Name => L.T("Programa solto");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        foreach (var f in ev.ExtraFiles.Where(System.IO.File.Exists))
            yield return F.File(f, FindingCategory.InstallFolder, 100, L.T("Arquivo do programa solto"));
    }
}

/// <summary>Caminhos que a internet (lista de saves de jogos) documenta para o programa. Só existem se estiverem mesmo no disco.</summary>
public sealed class DocumentedPathsScanner : IScanner
{
    public string Name => L.T("Locais documentados na internet");

    public IEnumerable<Finding> Scan(Evidence ev, CancellationToken ct)
    {
        var results = new List<Finding>();
        foreach (var dp in ev.OnlinePaths)
        {
            ct.ThrowIfCancellationRequested();
            var reason = L.F($"Documentado em {dp.Source}");
            if (dp.Kind == FindingKind.RegistryKey)
            {
                if (RegUtil.Exists(dp.Path)) results.Add(Web(F.Key(dp.Path, 90, reason)));
                continue;
            }
            foreach (var p in Online.PathTemplate.ResolveExisting(dp.Path))
            {
                var f = Directory.Exists(p) ? F.Dir(p, dp.Category, 90, reason) : F.File(p, dp.Category, 90, reason);
                results.Add(Web(f));
            }
        }
        return results;
    }

    private static Finding Web(Finding f) { f.FromWeb = true; return f; }
}

public static class ScanEngine
{
    public static IReadOnlyList<IScanner> DefaultScanners() => new IScanner[]
    {
        new FileSystemScanner(), new StoreExtrasScanner(), new RegistryScanner(), new ServiceScanner(),
        new TaskScanner(), new ShortcutScanner(), new TraceScanner(), new HostedComponentScanner(), new CacheScanner(),
        new PortableScanner(), new DocumentedPathsScanner(),
    };

    public static async Task<List<Finding>> RunAsync(Evidence ev, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ProtectionList.Invalidate(); // bibliotecas/unidades novas desde a última varredura também ficam protegidas
        var scanners = DefaultScanners();
        var tasks = scanners.Select(s => Task.Run(() =>
        {
            progress?.Report(L.F($"Procurando: {s.Name}..."));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { var list = s.Scan(ev, ct).ToList(); progress?.Report(L.F($"{s.Name}: {list.Count} item(ns) em {sw.Elapsed.TotalSeconds:0.0}s")); return list; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { progress?.Report(L.F($"{s.Name}: erro — {ex.Message}")); return new List<Finding>(); }
        }, ct)).ToList();
        var all = (await Task.WhenAll(tasks)).SelectMany(x => x).ToList();

        var merged = Merge(all);
        merged = Collapse(merged);

        progress?.Report(L.T("Calculando tamanhos e riscos..."));
        Parallel.ForEach(merged.Where(f => f.Kind is FindingKind.Directory or FindingKind.File), f => f.SizeBytes = PathUtil.Size(f.Path));
        foreach (var f in merged)
        {
            RiskClassifier.Classify(f, ev);
            // Caminho que só uma lista da internet documenta nunca é "Seguro": a lista pode estar errada (ou ter sido adulterada).
            if (f.FromWeb && f.Risk == RiskLevel.Safe) { f.Risk = RiskLevel.Caution; f.RiskReason = L.T("Local documentado só por uma lista da internet — confira antes de remover"); }
            // Fantasmas (programa já removido) e itens só documentados na web: nunca pré-marcados.
            f.SuggestedSelected = !f.IsBlocked && f.Risk == RiskLevel.Safe && f.Category != FindingCategory.Saves && !f.FromWeb && !ev.App.IsGhost;
        }
        return merged
            .OrderBy(f => f.Category).ThenBy(f => f.Risk).ThenByDescending(f => f.Confidence).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static List<Finding> Merge(List<Finding> all)
    {
        var map = new Dictionary<string, Finding>();
        foreach (var f in all)
        {
            if (!map.TryGetValue(f.Key, out var cur)) { map[f.Key] = f; continue; }
            var best = f.Confidence > cur.Confidence ? f : cur;
            var other = ReferenceEquals(best, f) ? cur : f;
            best.FromWeb = f.FromWeb && cur.FromWeb;   // só "da web" se nenhuma busca local confirmou
            foreach (var r in other.Reasons) if (!best.Reasons.Contains(r)) best.Reasons.Add(r);
            if (other.Category is FindingCategory.Saves or FindingCategory.InstallFolder) best.Category = other.Category;
            best.CautionNote ??= other.CautionNote;
            best.IsPublisherFolder |= other.IsPublisherFolder;
            map[f.Key] = best;
        }
        return map.Values.ToList();
    }

    /// <summary>Remove itens que já estão dentro de outra pasta/chave encontrada.</summary>
    internal static List<Finding> Collapse(List<Finding> list)
    {
        var dirs = list.Where(f => f.Kind == FindingKind.Directory).ToList();
        var keys = list.Where(f => f.Kind == FindingKind.RegistryKey).ToList();
        return list.Where(f =>
        {
            if (f.Kind is FindingKind.Directory or FindingKind.File)
                return !dirs.Any(p => !ReferenceEquals(p, f) && PathUtil.IsStrictlyUnder(f.Path, p.Path) && !p.IsPublisherFolder
                                      && p.Confidence >= f.Confidence && (p.Category == f.Category || p.Category == FindingCategory.InstallFolder)
                                      && f.Category != FindingCategory.Saves);
            if (f.Kind is FindingKind.RegistryKey)
                return !keys.Any(p => !ReferenceEquals(p, f) && PathUtil.IsStrictlyUnder(f.Path, p.Path) && !p.IsPublisherFolder && p.Confidence >= f.Confidence);
            if (f.Kind is FindingKind.RegistryValue)
                return !keys.Any(p => PathUtil.IsUnderOrEqual(f.Path, p.Path) && !p.IsPublisherFolder && p.Confidence >= f.Confidence);
            return true;
        }).ToList();
    }
}
