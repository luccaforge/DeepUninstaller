using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Actions;

public static class ZipBackup
{
    /// <summary>Compacta pastas/arquivos num .zip. Arquivos em uso são lidos com compartilhamento; os que falharem são listados.</summary>
    public static Task<(int files, List<string> skipped)> CreateAsync(string zipPath, IEnumerable<string> paths, IProgress<string>? progress = null, CancellationToken ct = default)
        => Task.Run(() =>
        {
            var skipped = new List<string>();
            int count = 0;
            Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            var index = new StringBuilder("Backup criado pelo DeepUninstaller em " + DateTime.Now.ToString("dd/MM/yyyy HH:mm") + "\r\n\r\n");
            int n = 0;
            foreach (var p in paths)
            {
                n++;
                var label = $"{n:D2}_{PathUtil.Leaf(p)}";
                index.AppendLine($"{label}  <=  {p}");
                IEnumerable<string> files = File.Exists(p) ? new[] { p }
                    : Directory.Exists(p) ? Directory.EnumerateFiles(p, "*", PathUtil.Deep) : Array.Empty<string>();
                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = File.Exists(p) ? Path.GetFileName(p) : Path.GetRelativePath(p, f);
                    var entryName = (label + "/" + rel).Replace('\\', '/');
                    try
                    {
                        using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                        try { entry.LastWriteTime = File.GetLastWriteTime(f); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
                        using var dst = entry.Open();
                        src.CopyTo(dst);
                        if (++count % 200 == 0) progress?.Report($"Compactando... {count} arquivos");
                    }
                    catch (Exception ex) { skipped.Add($"{f}: {ex.Message}"); }
                }
            }
            var idx = zip.CreateEntry("LEIA-ME_caminhos_originais.txt");
            using (var w = new StreamWriter(idx.Open(), Encoding.UTF8)) w.Write(index.ToString());
            progress?.Report($"Backup concluído: {count} arquivos.");
            return (count, skipped);
        }, ct);
}

public static partial class NativeUninstaller
{
    [GeneratedRegex(@"\\unins\d{3}\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InnoRx();

    public static bool HasNativeUninstaller(InstalledApp app) =>
        !app.IsGhost && !app.IsPortable &&
        (app.Source is AppSource.Steam || !string.IsNullOrWhiteSpace(app.UninstallString) || (app.IsWindowsInstaller && app.ProductCode != null));

    public static string Describe(InstalledApp app) => app.Source switch
    {
        AppSource.Steam => "Desinstalar pela Steam (confirme na janela da Steam)",
        AppSource.Portatil => "Programa solto: não tem desinstalador — a pasta/arquivo e as sobras dele serão removidos pelo DeepUninstaller",
        AppSource.Removido => "Este programa já foi removido — só as sobras dele serão procuradas",
        AppSource.Epic when string.IsNullOrWhiteSpace(app.UninstallString) => "A Epic não tem desinstalador próprio — a remoção será feita pelo DeepUninstaller",
        _ => "Executar o desinstalador oficial do programa"
    };

    public static ProcessStartInfo? Build(InstalledApp app, bool silent)
    {
        if (app.IsGhost || app.IsPortable) return null;
        if (app.Source == AppSource.Steam || string.IsNullOrWhiteSpace(app.UninstallString) && !(app.IsWindowsInstaller && app.ProductCode != null))
            return null;

        var cmd = app.UninstallString ?? "";
        if (app.IsWindowsInstaller && app.ProductCode != null && (cmd.Length == 0 || cmd.Contains("msiexec", StringComparison.OrdinalIgnoreCase)))
            return new ProcessStartInfo("msiexec.exe", $"/x {app.ProductCode}" + (silent ? " /passive /norestart" : "")) { UseShellExecute = true };

        if (silent && !string.IsNullOrWhiteSpace(app.QuietUninstallString)) cmd = app.QuietUninstallString!;
        if (cmd.Contains("://") && !cmd.Contains(":\\")) return new ProcessStartInfo(cmd) { UseShellExecute = true };

        var (file, args) = PathUtil.SplitCommand(cmd);
        if (silent && string.IsNullOrWhiteSpace(app.QuietUninstallString) && InnoRx().IsMatch(file))
            args = (args + " /VERYSILENT /SUPPRESSMSGBOXES /NORESTART").Trim();
        return new ProcessStartInfo(file, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(file) ?? "" };
    }

    /// <summary>
    /// Entrada registrada em HKCU (programa instalado só para o usuário). Qualquer programa sem privilégio consegue gravar
    /// ali, então o comando desta entrada NUNCA roda como administrador — roda como o usuário da sessão.
    /// (A busca e a remoção das sobras continuam com administrador, normalmente.)
    /// </summary>
    public static bool IsPerUser(InstalledApp app) =>
        app.UninstallKeyPath is { } k && (k.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) || k.StartsWith(@"HKEY_CURRENT_USER\", StringComparison.OrdinalIgnoreCase)
                                          || k.StartsWith(@"HKU\", StringComparison.OrdinalIgnoreCase) || k.StartsWith(@"HKEY_USERS\", StringComparison.OrdinalIgnoreCase));

    /// <summary>Roda o desinstalador e espera ele terminar (Inno/NSIS se copiam para o Temp e saem logo — o chamador confere se ainda está instalado).</summary>
    public static async Task<int?> RunAsync(InstalledApp app, ProcessStartInfo psi, CancellationToken ct)
    {
        Process? p;
        if (IsPerUser(app) && IsElevated)
        {
            var cmd = psi.FileName.Contains("://") && string.IsNullOrEmpty(psi.Arguments)
                ? $"explorer.exe \"{psi.FileName}\""
                : $"\"{psi.FileName}\"" + (string.IsNullOrWhiteSpace(psi.Arguments) ? "" : " " + psi.Arguments);
            Log.Info($"Desinstalador por usuário (sem administrador): {cmd}");
            p = UnelevatedLauncher.Start(cmd, psi.WorkingDirectory);
        }
        else
        {
            Log.Info($"Desinstalador: {psi.FileName} {psi.Arguments}");
            p = Process.Start(psi);
        }
        if (p is null) return null;
        using (p)
        {
            try { await p.WaitForExitAsync(ct); return p.ExitCode; }
            catch (InvalidOperationException) { return null; }
        }
    }

    private static bool IsElevated
    {
        get
        {
            try { return new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }
    }

    /// <summary>Aviso quando o desinstalador está num lugar onde instaladores de verdade não ficam (Temp, Downloads) ou não existe.</summary>
    public static string? SuspiciousUninstallerWarning(InstalledApp app)
    {
        if (!HasNativeUninstaller(app) || app.Source == AppSource.Steam) return null;
        var cmd = app.UninstallString ?? "";
        if (cmd.Length == 0 || cmd.Contains("://") || cmd.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) return null;
        var (file, _) = PathUtil.SplitCommand(cmd);
        var full = PathUtil.Normalize(file);
        if (full is null) return null;
        if (!File.Exists(full)) return $"O desinstalador registrado não existe mais ({full}). Provavelmente só as sobras serão removidas.";
        foreach (var bad in new[] { KnownDirs.Temp, KnownDirs.Downloads })
            if (PathUtil.IsUnderOrEqual(full, bad))
                return $"Atenção: o desinstalador registrado está em um local incomum ({full}). Confira se este programa é mesmo o que você pensa antes de executá-lo." +
                       (IsPerUser(app) ? " Ele vai rodar SEM privilégio de administrador." : "");
        return null;
    }

    public static void StartSteamUninstall(string appid) =>
        Process.Start(new ProcessStartInfo($"steam://uninstall/{appid}") { UseShellExecute = true });

    public static bool StillInstalled(InstalledApp app) => app.Source switch
    {
        AppSource.Steam => app.ManifestPath != null && File.Exists(app.ManifestPath),
        AppSource.Epic when app.UninstallKeyPath is null => app.ManifestPath != null && File.Exists(app.ManifestPath),
        _ => app.UninstallKeyPath != null && RegUtil.Exists(app.UninstallKeyPath)
    };

    public static string? LauncherRunningWarning(InstalledApp app) => app.Source switch
    {
        AppSource.Epic when ProcUtil.IsRunning("EpicGamesLauncher") => "O Epic Games Launcher está aberto. Feche-o antes de remover para ele não recriar os arquivos.",
        AppSource.Gog when ProcUtil.IsRunning("GalaxyClient") => "O GOG Galaxy está aberto. Feche-o antes de continuar.",
        AppSource.Ubisoft when ProcUtil.IsRunning("upc", "UbisoftConnect") => "O Ubisoft Connect está aberto. Feche-o antes de continuar.",
        AppSource.Ea when ProcUtil.IsRunning("EADesktop") => "O EA app está aberto. Feche-o antes de continuar.",
        _ => null
    };
}

public sealed class AppSettings
{
    public int AutoPurgeDays { get; set; } = 30;
    public bool DryRun { get; set; } = true;
    public bool SilentUninstall { get; set; }
    public string? BackupFolder { get; set; }
    /// <summary>Consulta a internet (nome do programa → Wikidata/ícones, lista de saves de jogos). Só o nome é enviado.</summary>
    /// <remarks>Desligado até o usuário aceitar (LGPD): o aviso de consentimento aparece na primeira abertura.</remarks>
    public bool OnlineEnabled { get; set; }
    public bool OnlineConsentShown { get; set; }
    /// <summary>Detecta instaladores abrindo e registra o que eles criam, sem o usuário fazer nada.</summary>
    public bool AutoMonitor { get; set; } = true;
    /// <summary>"Não mostrar novamente" do aviso de atualização: quando ligado, o programa não procura nem avisa de versões novas.</summary>
    public bool UpdatePromptDisabled { get; set; }
    /// <summary>Aba Processos: reúne linhas relacionadas (programa + ajudantes, serviços do Windows...) numa só.</summary>
    public bool ProcSummaryMode { get; set; }
    /// <summary>Pastas extras onde procurar programas soltos.</summary>
    public List<string> ExtraFolders { get; set; } = new();

    /// <summary>Uma configuração por usuário do PC (ProgramData\DeepUninstaller\users\SID\settings.json).</summary>
    private static string FilePath => Path.Combine(KnownDirs.DataRoot, "users", CurrentSid, "settings.json");
    private static string LegacyPath => Path.Combine(KnownDirs.DataRoot, "settings.json");

    private static string CurrentSid
    {
        get
        {
            var sid = UserContext.Current?.Sid;
            if (sid is null) try { sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value; } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            return sid ?? "default";
        }
    }

    public static AppSettings Load()
    {
        foreach (var path in new[] { FilePath, LegacyPath }) // a versão antiga guardava uma configuração só, para o PC inteiro
        {
            try
            {
                if (File.Exists(path)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new();
            }
            catch (Exception ex) { Log.Warn($"Configurações inválidas em {path}; usando o padrão", ex); }
        }
        return new();
    }

    /// <summary>Salva. Devolve false (e registra no log) se não conseguiu.</summary>
    public bool Save()
    {
        try
        {
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Não foi possível salvar as configurações", ex);
            return false;
        }
    }

    public string EffectiveBackupFolder => BackupFolder ?? Path.Combine(KnownDirs.Documents, "DeepUninstaller Backups");
}
