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
            var index = new StringBuilder(L.T("Backup criado pelo DeepUninstaller em ") + DateTime.Now.ToString(L.DateTime) + "\r\n\r\n");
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
                        if (++count % 200 == 0) progress?.Report(L.F($"Compactando... {count} arquivos"));
                    }
                    catch (Exception ex) { skipped.Add($"{f}: {ex.Message}"); }
                }
            }
            var idx = zip.CreateEntry("LEIA-ME_caminhos_originais.txt");
            using (var w = new StreamWriter(idx.Open(), Encoding.UTF8)) w.Write(index.ToString());
            progress?.Report(L.F($"Backup concluído: {count} arquivos."));
            return (count, skipped);
        }, ct);
}

public static partial class NativeUninstaller
{
    [GeneratedRegex(@"\\unins\d{3}\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InnoRx();

    public static bool HasNativeUninstaller(InstalledApp app) =>
        !app.IsGhost && !app.IsPortable &&
        (app.Source is AppSource.Steam || app.IsPackaged || !string.IsNullOrWhiteSpace(app.UninstallString) || (app.IsWindowsInstaller && app.ProductCode != null));

    public static string Describe(InstalledApp app) => app.Source switch
    {
        AppSource.Steam => L.T("Desinstalar pela Steam (confirme na janela da Steam)"),
        AppSource.Loja or AppSource.Xbox => L.T("Remover o app pelo Windows (o mesmo que desinstalar pelas Configurações)"),
        AppSource.Portatil => L.T("Programa solto: não tem desinstalador — a pasta/arquivo e as sobras dele serão removidos pelo DeepUninstaller"),
        AppSource.Removido => L.T("Este programa já foi removido — só as sobras dele serão procuradas"),
        AppSource.Epic when string.IsNullOrWhiteSpace(app.UninstallString) => L.T("A Epic não tem desinstalador próprio — a remoção será feita pelo DeepUninstaller"),
        _ => L.T("Executar o desinstalador oficial do programa")
    };

    public static ProcessStartInfo? Build(InstalledApp app, bool silent)
    {
        if (app.IsGhost || app.IsPortable || app.IsPackaged) return null;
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
        else if (silent && string.IsNullOrWhiteSpace(app.QuietUninstallString) && IsNsis(file) && !Regex.IsMatch(args, @"(^|\s)/S(\s|$)"))
            args = ("/S " + args).Trim();   // maiúsculo: o NSIS diferencia. Vem antes porque "_?=" tem que ser sempre o último.
        return new ProcessStartInfo(file, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(file) ?? "" };
    }

    /// <summary>
    /// Desinstalador feito com NSIS (Nullsoft): aceita "/S" para rodar sem perguntas. Reconhecido pela assinatura gravada no próprio
    /// arquivo, nunca pelo nome: passar "/S" a outro tipo de desinstalador poderia ter outro significado.
    /// </summary>
    internal static bool IsNsis(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return false;
            using var fs = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[(int)Math.Min(fs.Length, 4 * 1024 * 1024)];
            fs.ReadExactly(buf);
            // 0xDEADBEEF + "NullsoftInst" = cabeçalho dos dados do NSIS.
            return buf.AsSpan().IndexOf(new byte[] { 0xEF, 0xBE, 0xAD, 0xDE, (byte)'N', (byte)'u', (byte)'l', (byte)'l', (byte)'s', (byte)'o', (byte)'f', (byte)'t', (byte)'I', (byte)'n', (byte)'s', (byte)'t' }) >= 0;
        }
        catch (Exception ex) { Log.Swallowed(ex); return false; }
    }

    /// <summary>Dá para desinstalar sem nenhuma janela? (MSI, Inno Setup, NSIS, app da Loja ou comando silencioso informado pelo programa)</summary>
    public static bool SupportsSilent(InstalledApp app)
    {
        if (app.IsPackaged) return true;
        if (!HasNativeUninstaller(app) || app.Source == AppSource.Steam) return false;
        if (!string.IsNullOrWhiteSpace(app.QuietUninstallString)) return true;
        var cmd = app.UninstallString ?? "";
        if (app.IsWindowsInstaller && app.ProductCode != null && (cmd.Length == 0 || cmd.Contains("msiexec", StringComparison.OrdinalIgnoreCase))) return true;
        if (cmd.Contains("://")) return false;
        var (file, _) = PathUtil.SplitCommand(cmd);
        return InnoRx().IsMatch(file) || IsNsis(file);
    }

    /// <summary>
    /// Roda o desinstalador de qualquer tipo (comum, Steam, Loja) e espera o programa sumir da lista do Windows.
    /// Devolve null se saiu, ou o motivo por que ainda está instalado.
    /// </summary>
    public static async Task<string?> UninstallAndWaitAsync(InstalledApp app, bool silent, TimeSpan timeout, CancellationToken ct)
    {
        if (app.IsPackaged) return await StoreInventory.RemoveAsync(app, ct);
        if (app.Source == AppSource.Steam && app.StoreId != null) StartSteamUninstall(app.StoreId);
        else if (Build(app, silent) is { } psi)
        {
            var code = await RunAsync(app, psi, ct);
            // 1602 = cancelado pelo usuário (MSI). Não adianta esperar.
            if (code == 1602 && StillInstalled(app)) return L.T("Cancelado no desinstalador");
        }
        else return null;
        // Inno/NSIS se copiam para o Temp e o original sai logo: o que vale é o registro sumir.
        var until = DateTime.UtcNow + timeout;
        while (StillInstalled(app) && DateTime.UtcNow < until) await Task.Delay(1000, ct);
        return StillInstalled(app) ? L.T("O desinstalador terminou ou foi fechado, mas o programa ainda aparece como instalado") : null;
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
        if (!File.Exists(full)) return L.F($"O desinstalador registrado não existe mais ({full}). Provavelmente só as sobras serão removidas.");
        foreach (var bad in new[] { KnownDirs.Temp, KnownDirs.Downloads })
            if (PathUtil.IsUnderOrEqual(full, bad))
                return L.F($"Atenção: o desinstalador registrado está em um local incomum ({full}). Confira se este programa é mesmo o que você pensa antes de executá-lo.") +
                       (IsPerUser(app) ? L.T(" Ele vai rodar SEM privilégio de administrador.") : "");
        return null;
    }

    public static void StartSteamUninstall(string appid) =>
        Process.Start(new ProcessStartInfo($"steam://uninstall/{appid}") { UseShellExecute = true });

    public static bool StillInstalled(InstalledApp app) => app.Source switch
    {
        AppSource.Steam => app.ManifestPath != null && File.Exists(app.ManifestPath),
        AppSource.Loja or AppSource.Xbox => app.StoreId != null && StoreInventory.IsInstalled(app.StoreId),
        AppSource.Epic when app.UninstallKeyPath is null => app.ManifestPath != null && File.Exists(app.ManifestPath),
        _ => app.UninstallKeyPath != null && RegUtil.Exists(app.UninstallKeyPath)
    };

    public static string? LauncherRunningWarning(InstalledApp app) => app.Source switch
    {
        AppSource.Epic when ProcUtil.IsRunning("EpicGamesLauncher") => L.T("O Epic Games Launcher está aberto. Feche-o antes de remover para ele não recriar os arquivos."),
        AppSource.Gog when ProcUtil.IsRunning("GalaxyClient") => L.T("O GOG Galaxy está aberto. Feche-o antes de continuar."),
        AppSource.Ubisoft when ProcUtil.IsRunning("upc", "UbisoftConnect") => L.T("O Ubisoft Connect está aberto. Feche-o antes de continuar."),
        AppSource.Ea when ProcUtil.IsRunning("EADesktop") => L.T("O EA app está aberto. Feche-o antes de continuar."),
        _ => null
    };
}

public sealed class AppSettings
{
    public int AutoPurgeDays { get; set; } = 30;
    /// <summary>Prazo de sessões que guardam saves de jogo.</summary>
    public int AutoPurgeSavesDays { get; set; } = 180;
    /// <summary>Criar um ponto de restauração do Windows antes de remover.</summary>
    public bool RestorePoint { get; set; }
    /// <summary>Fechar a janela esconde o programa perto do relógio (o monitor de instalações continua) em vez de sair.</summary>
    public bool MinimizeToTray { get; set; }
    /// <summary>Idioma da interface: "pt", "en" ou null (segue o Windows).</summary>
    public string? Language { get; set; }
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

    public static string DefaultBackupFolder => Path.Combine(KnownDirs.Documents, "DeepUninstaller Backups");
    /// <summary>Vazio ou inválido (de versões antigas) vale como "não escolhido": usa a pasta padrão.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveBackupFolder => IsValidFolder(BackupFolder) ? BackupFolder!.Trim() : DefaultBackupFolder;

    /// <summary>Caminho completo, numa unidade que existe.</summary>
    public static bool IsValidFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var p = path.Trim();
            if (!Path.IsPathFullyQualified(p) || p.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
            var full = Path.GetFullPath(p);
            return full.AsSpan(Path.GetPathRoot(full)!.Length).IndexOfAny("*?\"<>|:") < 0 && Directory.Exists(Path.GetPathRoot(full));
        }
        catch { return false; }
    }
}
