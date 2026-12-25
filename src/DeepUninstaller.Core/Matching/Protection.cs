using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Matching;

public static class ProtectionList
{
    private sealed record Lists(
        HashSet<string> BlockedExact,
        List<string> BlockedTree,
        List<string> AllowedTree,
        List<(string root, string why)> DangerTree);

    // Recalculada a cada 30 s no máximo: bibliotecas da Steam criadas e unidades conectadas depois que o
    // programa abriu também ficam protegidas (antes era calculada uma vez só, na abertura).
    private static Lists? _data;
    private static DateTime _builtUtc;
    private static readonly object BuildGate = new();
    private static Lists Data
    {
        get
        {
            var d = _data;
            if (d != null && DateTime.UtcNow - _builtUtc < TimeSpan.FromSeconds(30)) return d;
            lock (BuildGate)
            {
                if (_data != null && DateTime.UtcNow - _builtUtc < TimeSpan.FromSeconds(30)) return _data;
                _data = Build();
                _builtUtc = DateTime.UtcNow;
                return _data;
            }
        }
    }

    /// <summary>Força recalcular na próxima consulta (ex.: começo de uma varredura).</summary>
    public static void Invalidate() { lock (BuildGate) _data = null; }

    private static Lists Build()
    {
        var blockedExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blockedTree = new List<string>();
        var allowedTree = new List<string>();
        var dangerTree = new List<(string, string)>();

        void BE(string? p) { var n = PathUtil.Normalize(p); if (n != null) blockedExact.Add(n); }
        void BT(string? p) { var n = PathUtil.Normalize(p); if (n != null) blockedTree.Add(n); }
        void AT(string? p) { var n = PathUtil.Normalize(p); if (n != null) allowedTree.Add(n); }
        void DT(string? p, string why) { var n = PathUtil.Normalize(p); if (n != null) dangerTree.Add((n, why)); }

        foreach (var d in DriveInfo.GetDrives()) BE(d.Name);
        BT(KnownDirs.Windows);
        BT(Path.Combine(KnownDirs.ProgramFiles, "WindowsApps"));
        BT(Path.Combine(KnownDirs.ProgramData, "Microsoft"));
        BT(KnownDirs.DataRoot);
        // O próprio DeepUninstaller (onde ele está rodando) nunca é sobra de outro programa.
        var own = PathUtil.Normalize(Path.GetDirectoryName(Environment.ProcessPath));
        if (own != null && Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").StartsWith("DeepUninstaller", StringComparison.OrdinalIgnoreCase)
            && !blockedExact.Contains(own) && own.Length > 3)
            BT(own);
        foreach (var d in DriveInfo.GetDrives())
        {
            BT(Path.Combine(d.Name, "System Volume Information"));
            BT(Path.Combine(d.Name, "$Recycle.Bin"));
            BT(Path.Combine(d.Name, "Recovery"));
            BT(Path.Combine(d.Name, "DeepUninstaller.Quarantine"));
        }

        // Perfis de OUTROS usuários do PC: nada dentro deles é sobra do programa sendo removido aqui.
        foreach (var profile in PathUtil.Dirs(KnownDirs.UsersRoot))
        {
            var leaf = PathUtil.Leaf(profile);
            if (PathUtil.IsUnderOrEqual(KnownDirs.UserProfile, profile) || leaf.Equals("Public", StringComparison.OrdinalIgnoreCase)) continue;
            BT(profile);
        }

        foreach (var p in new[]
        {
            KnownDirs.UsersRoot, KnownDirs.UserProfile, Path.Combine(KnownDirs.UserProfile, "AppData"), KnownDirs.Roaming, KnownDirs.Local,
            KnownDirs.LocalLow, KnownDirs.ProgramData, KnownDirs.ProgramFiles, KnownDirs.ProgramFilesX86, KnownDirs.CommonFiles,
            KnownDirs.CommonFilesX86, KnownDirs.Documents, KnownDirs.SavedGames, KnownDirs.Desktop, KnownDirs.PublicDesktop,
            KnownDirs.PublicDocuments, KnownDirs.StartMenuPrograms, KnownDirs.CommonStartMenuPrograms, KnownDirs.Temp,
            KnownDirs.LocalPrograms, KnownDirs.Downloads, Path.Combine(KnownDirs.Documents, "My Games"),
            KnownDirs.Pictures, KnownDirs.Music,
            KnownDirs.Videos, KnownDirs.OneDrive,
            Path.GetDirectoryName(KnownDirs.StartMenuPrograms), Path.GetDirectoryName(KnownDirs.CommonStartMenuPrograms),
            Path.Combine(KnownDirs.UsersRoot, "Public"), Path.Combine(KnownDirs.UsersRoot, "Default"),
            KnownDirs.TaskbarPins, Path.Combine(KnownDirs.TaskbarPins, "TaskBar"), Path.Combine(KnownDirs.TaskbarPins, "StartMenu"),
            Path.Combine(KnownDirs.UserProfile, ".config"), Path.Combine(KnownDirs.UserProfile, "OneDrive"),
        }) BE(p);

        // Áreas dentro de pastas da Microsoft onde os programas legitimamente criam coisas.
        AT(KnownDirs.StartMenuPrograms);
        AT(KnownDirs.CommonStartMenuPrograms);
        AT(KnownDirs.TaskbarPins);
        AT(Path.Combine(KnownDirs.Windows, "Prefetch"));
        AT(Path.Combine(KnownDirs.ProgramData, @"Microsoft\Windows\WER\ReportArchive"));
        AT(Path.Combine(KnownDirs.ProgramData, @"Microsoft\Windows\WER\ReportQueue"));
        AT(Path.Combine(KnownDirs.Local, @"Microsoft\Windows\WER\ReportArchive"));
        AT(Path.Combine(KnownDirs.Local, @"Microsoft\Windows\WER\ReportQueue"));

        DT(Path.Combine(KnownDirs.Local, "Microsoft"), L.T("Pasta de componentes da Microsoft/Windows"));
        DT(Path.Combine(KnownDirs.Roaming, "Microsoft"), L.T("Pasta de componentes da Microsoft/Windows"));
        DT(Path.Combine(KnownDirs.Local, "Packages"), L.T("Pasta de aplicativos da Microsoft Store"));
        DT(Path.Combine(KnownDirs.ProgramFiles, "dotnet"), L.T("Runtime .NET compartilhado"));
        DT(Path.Combine(KnownDirs.ProgramFilesX86, "dotnet"), L.T("Runtime .NET compartilhado"));
        DT(Path.Combine(KnownDirs.CommonFiles, "microsoft shared"), L.T("Componentes compartilhados da Microsoft"));
        DT(Path.Combine(KnownDirs.CommonFilesX86, "microsoft shared"), L.T("Componentes compartilhados da Microsoft"));
        foreach (var pf in new[] { KnownDirs.ProgramFiles, KnownDirs.ProgramFilesX86 })
        {
            foreach (var d in PathUtil.Dirs(pf))
            {
                var leaf = PathUtil.Leaf(d);
                if (leaf.StartsWith("Windows ", StringComparison.OrdinalIgnoreCase) || leaf.Equals("Microsoft.NET", StringComparison.OrdinalIgnoreCase)
                    || leaf.Equals("Reference Assemblies", StringComparison.OrdinalIgnoreCase) || leaf.Equals("Windows Kits", StringComparison.OrdinalIgnoreCase)
                    || leaf.Equals("Internet Explorer", StringComparison.OrdinalIgnoreCase) || leaf.Equals("Microsoft Update Health Tools", StringComparison.OrdinalIgnoreCase))
                    DT(d, L.T("Componente do Windows"));
            }
        }

        // Launchers: as raízes e as pastas de biblioteca nunca podem ser removidas.
        var steam = SteamLocator.SteamRoot();
        if (steam != null)
        {
            BE(steam);
            BE(Path.Combine(steam, "userdata"));
            foreach (var u in PathUtil.Dirs(Path.Combine(steam, "userdata"))) BE(u);
            BE(Path.Combine(steam, "appcache")); BE(Path.Combine(steam, "appcache", "stats"));
            DT(Path.Combine(steam, "config"), L.T("Configuração da Steam"));
            DT(Path.Combine(steam, "bin"), L.T("Arquivos da Steam"));
            DT(Path.Combine(steam, "package"), L.T("Arquivos da Steam"));
        }
        foreach (var lib in SteamLocator.Libraries())
        {
            BE(lib);
            foreach (var sub in new[] { "steamapps", @"steamapps\common", @"steamapps\workshop", @"steamapps\workshop\content", @"steamapps\shadercache",
                         @"steamapps\compatdata", @"steamapps\downloading", @"steamapps\temp", @"steamapps\sourcemods" })
                BE(Path.Combine(lib, sub));
            DT(Path.Combine(lib, @"steamapps\common\Steamworks Shared"), L.T("Redistribuíveis compartilhados por todos os jogos da Steam"));
            DT(Path.Combine(lib, @"steamapps\common\Steam Controller Configs"), L.T("Configurações de controle da Steam"));
        }
        foreach (var p in new[]
        {
            Path.Combine(KnownDirs.ProgramFiles, "Epic Games"), Path.Combine(KnownDirs.ProgramFilesX86, "Epic Games"),
            Path.Combine(KnownDirs.ProgramData, "Epic"), Path.Combine(KnownDirs.ProgramData, @"Epic\EpicGamesLauncher"),
            Path.Combine(KnownDirs.ProgramData, @"Epic\EpicGamesLauncher\Data"), EpicInventory.ManifestsDir,
            Path.Combine(KnownDirs.ProgramFilesX86, "GOG Galaxy"), Path.Combine(KnownDirs.ProgramFilesX86, @"GOG Galaxy\Games"),
            Path.Combine(KnownDirs.ProgramFiles, "EA Games"), Path.Combine(KnownDirs.ProgramFiles, "Electronic Arts"),
            Path.Combine(KnownDirs.ProgramFilesX86, "Ubisoft"), Path.Combine(KnownDirs.ProgramFilesX86, @"Ubisoft\Ubisoft Game Launcher"),
            Path.Combine(KnownDirs.ProgramFilesX86, @"Ubisoft\Ubisoft Game Launcher\games"), Path.Combine(KnownDirs.ProgramFilesX86, @"Ubisoft\Ubisoft Game Launcher\savegames"),
        }) BE(p);
        var ubi = PathUtil.Normalize(RegUtil.GetString(@"HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher", "InstallDir"));
        if (ubi != null) { BE(ubi); BE(Path.Combine(ubi, "savegames")); BE(Path.Combine(ubi, "games")); foreach (var u in PathUtil.Dirs(Path.Combine(ubi, "savegames"))) BE(u); }

        return new Lists(blockedExact, blockedTree, allowedTree, dangerTree);
    }

    /// <summary>blocked = nunca pode ser removido; reason != null = perigoso (pode ser liberado).</summary>
    public static (bool blocked, string? reason) CheckPath(string path)
    {
        var d = Data;
        var p = PathUtil.Normalize(path) ?? path;
        if (d.BlockedExact.Contains(p)) return (true, L.T("Pasta essencial do sistema ou do launcher"));
        // Contém alguma raiz protegida (ex.: uma pasta que contém a biblioteca da Steam)
        foreach (var e in d.BlockedExact) if (e.Length > 3 && PathUtil.IsStrictlyUnder(e, p)) return (true, L.F($"Contém a pasta protegida {e}"));
        if (d.AllowedTree.Any(a => PathUtil.IsStrictlyUnder(p, a))) return (false, null);
        foreach (var t in d.BlockedTree) if (PathUtil.IsUnderOrEqual(p, t)) return (true, L.T("Dentro de uma pasta protegida do Windows"));
        foreach (var (root, why) in d.DangerTree) if (PathUtil.IsUnderOrEqual(p, root)) return (false, why);
        return (false, null);
    }

    /// <summary>Pasta que contém o DeepUninstaller (o executável ou o projeto dele): nunca é sobra de outro programa.</summary>
    public static bool IsOwnAppFolder(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            if (File.Exists(Path.Combine(dir, "DeepUninstaller.exe")) || File.Exists(Path.Combine(dir, "DeepUninstaller.sln"))
                || File.Exists(Path.Combine(dir, "DeepUninstaller.Core.dll")) || File.Exists(Path.Combine(dir, "DeepUninstaller.Core.pdb"))) return true;
            var own = Path.GetDirectoryName(Environment.ProcessPath);
            return own != null && Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").StartsWith("DeepUninstaller", StringComparison.OrdinalIgnoreCase)
                   && PathUtil.IsUnderOrEqual(own, dir);
        }
        catch { return false; }
    }

    private static readonly string[] BlockedKeysExact =
    {
        "HKLM", "HKCU", @"HKLM\SOFTWARE", @"HKCU\Software", @"HKLM\SOFTWARE\WOW6432Node", @"HKLM\SOFTWARE\Classes", @"HKCU\Software\Classes",
        @"HKLM\SOFTWARE\WOW6432Node\Classes", @"HKLM\SOFTWARE\Microsoft", @"HKCU\Software\Microsoft", @"HKLM\SOFTWARE\WOW6432Node\Microsoft",
        @"HKLM\SOFTWARE\Policies", @"HKCU\Software\Policies", @"HKLM\SOFTWARE\Clients", @"HKLM\SOFTWARE\RegisteredApplications",
        @"HKLM\SOFTWARE\Classes\CLSID", @"HKCU\Software\Classes\CLSID", @"HKLM\SOFTWARE\WOW6432Node\Classes\CLSID",
        @"HKLM\SOFTWARE\Classes\TypeLib", @"HKLM\SOFTWARE\Classes\Interface", @"HKLM\SOFTWARE\Classes\AppID",
        @"HKCU\Software\Valve", @"HKCU\Software\Valve\Steam", @"HKCU\Software\Valve\Steam\Apps", @"HKLM\SOFTWARE\WOW6432Node\Valve",
        @"HKLM\SOFTWARE\WOW6432Node\Valve\Steam", @"HKLM\SOFTWARE\Valve", @"HKLM\SOFTWARE\Valve\Steam",
        @"HKLM\SOFTWARE\WOW6432Node\GOG.com", @"HKLM\SOFTWARE\WOW6432Node\GOG.com\Games", @"HKLM\SOFTWARE\WOW6432Node\Ubisoft",
        @"HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher", @"HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs",
        @"HKLM\SOFTWARE\Classes\Installer", @"HKLM\SOFTWARE\Classes\Installer\Products", @"HKLM\SOFTWARE\Classes\Installer\Features",
        @"HKCU\Software\Microsoft\Installer\Products",
    };

    public static (bool blocked, string? reason) CheckRegistry(string keyPath, bool isValue)
    {
        var k = keyPath.TrimEnd('\\');
        if (!isValue)
        {
            if (BlockedKeysExact.Any(b => b.Equals(k, StringComparison.OrdinalIgnoreCase))) return (true, L.T("Chave essencial do registro"));
            foreach (var root in UninstallRoots.All) if (k.Equals(root, StringComparison.OrdinalIgnoreCase)) return (true, L.T("Raiz das entradas de desinstalação"));
            if (k.StartsWith(@"HKLM\SYSTEM", StringComparison.OrdinalIgnoreCase)) return (true, L.T("Configuração do sistema (HKLM\\SYSTEM)"));
            if (k.EndsWith(@"\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase) || k.EndsWith(@"\CurrentVersion\RunOnce", StringComparison.OrdinalIgnoreCase)
                || k.EndsWith(@"\App Paths", StringComparison.OrdinalIgnoreCase)) return (true, L.T("Chave compartilhada do Windows"));
            if (k.Contains(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)
                && !k.Contains(@"\CurrentVersion\Uninstall\", StringComparison.OrdinalIgnoreCase)
                && !k.Contains(@"\CurrentVersion\App Paths\", StringComparison.OrdinalIgnoreCase)
                && !k.Contains(@"\Installer\", StringComparison.OrdinalIgnoreCase))
                return (false, L.T("Chave dentro da área da Microsoft/Windows"));
        }
        return (false, null);
    }
}

public static class RiskClassifier
{
    public static void Classify(Finding f, Evidence ev)
    {
        f.Risk = RiskLevel.Safe;
        f.RiskReason = null;
        f.IsBlocked = false;

        (bool blocked, string? reason) prot = f.Kind switch
        {
            FindingKind.Directory or FindingKind.File => ProtectionList.CheckPath(f.Path),
            FindingKind.RegistryKey => ProtectionList.CheckRegistry(f.Path, false),
            FindingKind.RegistryValue => ProtectionList.CheckRegistry(f.Path, true),
            _ => (false, null)
        };
        if (prot.blocked) { Danger(f, prot.reason!); f.IsBlocked = true; return; }
        if (f.Kind == FindingKind.Directory && ProtectionList.IsOwnAppFolder(f.Path))
        { Danger(f, L.T("Pasta do próprio DeepUninstaller")); f.IsBlocked = true; return; }
        // Os dados do próprio app da Loja ficam numa área que, em geral, é perigosa (Local\Packages) — mas a pasta com a família EXATA dele é só dele.
        bool ownPackage = ev.App.IsPackaged && ev.App.StoreId != null && f.Confidence == 100
            && (f.Path.Equals(Path.Combine(KnownDirs.Local, "Packages", ev.App.StoreId), StringComparison.OrdinalIgnoreCase)
                || f.Kind == FindingKind.RegistryKey && f.Path.EndsWith(@"\BackgroundAccessApplications\" + ev.App.StoreId, StringComparison.OrdinalIgnoreCase));
        if (prot.reason != null && !ownPackage) { Danger(f, prot.reason); return; }

        if (f.Kind is FindingKind.Directory or FindingKind.File)
        {
            // Componente: a pasta do programa principal (ou qualquer pasta que a contenha) nunca sai.
            var host = ev.HostDirs.FirstOrDefault(h => PathUtil.IsUnderOrEqual(h.Dir, f.Path));
            if (host.Dir != null) { Danger(f, L.F($"Pasta do programa principal “{host.Host}” — só os arquivos deste componente serão removidos")); f.IsBlocked = true; return; }
            if (f.IsComponentFile) { if (f.Confidence < 80) Caution(f, L.T("Arquivo dentro da pasta do programa principal — confira")); return; }

            var underTarget = ev.IsUnderInstallDir(f.Path);
            foreach (var o in ev.OtherApps.Where(o => !o.IsComponentOfTarget))
            {
                foreach (var od in o.InstallDirs)
                {
                    if (PathUtil.IsUnderOrEqual(od, f.Path)) { Danger(f, L.F($"Contém a instalação de “{o.Name}”")); f.IsBlocked = !underTarget && PathUtil.IsStrictlyUnder(od, f.Path); return; }
                    if (!underTarget && PathUtil.IsStrictlyUnder(f.Path, od)) { Danger(f, L.F($"Está dentro da pasta de “{o.Name}”")); return; }
                }
            }
            if (!underTarget && EvidenceBuilder.SharedRuntimeRx().IsMatch(PathUtil.Leaf(f.Path)))
            { Danger(f, L.T("Parece ser um componente compartilhado (runtime/redistribuível)")); return; }
        }

        // Programa já removido: se um programa que está instalado AGORA tem o mesmo nome (ex.: você reinstalou uma versão nova),
        // o item pode ser dele — nunca tratar como seguro.
        if (ev.App.IsGhost && f.Confidence < 100 && f.Kind is FindingKind.Directory or FindingKind.File or FindingKind.RegistryKey)
        {
            var name = f.Kind == FindingKind.File ? Path.GetFileNameWithoutExtension(f.Path) : PathUtil.Leaf(f.Path);
            var liveOwner = ev.OtherApps.FirstOrDefault(o => !o.IsComponentOfTarget && o.Tokens.Contains(TextNorm.Compact(name)));
            if (liveOwner != null)
            {
                f.LiveOwner = liveOwner.Name;
                Danger(f, L.F($"Mesmo nome de um programa que está instalado agora: “{liveOwner.Name}” — pode ser dele, não do que foi removido")); return;
            }
        }

        if (f.Confidence < 90)
        {
            var leaf = TextNorm.Compact(f.Kind is FindingKind.RegistryValue ? PathUtil.Leaf(f.ValueName ?? "") : PathUtil.Leaf(f.Path));
            var owner = ev.OtherApps.FirstOrDefault(o => o.Tokens.Contains(leaf));
            if (owner != null && !ev.NameTokens.Contains(leaf) && !ev.FolderTokens.Contains(leaf))
            {
                if (ev.App.IsGhost) f.LiveOwner = owner.Name;
                Danger(f, L.F($"O nome corresponde a outro programa instalado: “{owner.Name}”")); return;
            }
            if (f.IsPublisherFolder && ev.PublisherHasOtherApps)
            { Danger(f, L.T("Pasta do fabricante — há outros programas dele instalados")); return; }
        }

        if (f.Category == FindingCategory.Saves) { Caution(f, L.T("Contém saves/progresso — faça backup se quiser manter")); return; }
        if (f.Category == FindingCategory.InstallFolder && ev.HostedComponents.Count > 0)
            f.Reasons.Add(L.F($"inclui também: {string.Join(", ", ev.HostedComponents)}"));
        if (f.CautionNote != null) { Caution(f, f.CautionNote); return; }
        if (f.Confidence < 80) { Caution(f, L.T("Encontrado só por semelhança de nome — confira antes de remover")); return; }
    }

    private static void Danger(Finding f, string why) { f.Risk = RiskLevel.Dangerous; f.RiskReason = why; }
    private static void Caution(Finding f, string why) { f.Risk = RiskLevel.Caution; f.RiskReason = why; }
}
