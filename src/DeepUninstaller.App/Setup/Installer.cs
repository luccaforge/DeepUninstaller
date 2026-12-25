using System.Diagnostics;
using System.IO;
using System.Reflection;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Processes;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.App.Setup;

/// <summary>
/// Instalação e desinstalação do próprio DeepUninstaller (sem UI).
/// O instalador É o programa: "DeepUninstaller-Setup.exe" se copia para a pasta escolhida como DeepUninstaller.exe,
/// e o mesmo executável desinstala com --uninstall. Assim não há runtime .NET duplicado nem um Uninstall.exe de 138 MB.
/// </summary>
static class Installer
{
    const string AppName = "DeepUninstaller";
    const string ExeName = "DeepUninstaller.exe";
    const string LegacyUninstallExe = "Uninstall.exe";
    const string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeepUninstaller";

    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";

    public static string DefaultDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);

    static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), AppName + ".lnk");
    static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), AppName + ".lnk");

    /// <summary>Garante que a pasta escolhida termine em "DeepUninstaller" — assim a desinstalação nunca mexe em pastas alheias.</summary>
    public static string NormalizeDir(string dir)
    {
        dir = Path.GetFullPath(dir.Trim().TrimEnd('\\', '/'));
        return Path.GetFileName(dir).Equals(AppName, StringComparison.OrdinalIgnoreCase) ? dir : Path.Combine(dir, AppName);
    }

    public static string? ReadInstallDir()
    {
        using var k = Registry.LocalMachine.OpenSubKey(RegKey);
        return k?.GetValue("InstallLocation") as string is { Length: > 0 } s && Directory.Exists(s) ? s : null;
    }

    /// <summary>Versão registrada em "Aplicativos instalados" (null = não instalado ou registro sem versão).</summary>
    public static System.Version? ReadInstalledVersion()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(RegKey);
            if (k?.GetValue("DisplayVersion") is string s && System.Version.TryParse(s, out var v)) return v;
            // Registro sem versão: usa a do próprio executável instalado.
            if (ReadInstallDir() is { } dir && File.Exists(Path.Combine(dir, ExeName))
                && FileVersionInfo.GetVersionInfo(Path.Combine(dir, ExeName)).FileVersion is { } fv && System.Version.TryParse(fv, out var v2)) return v2;
        }
        catch (Exception ex) { Log.Swallowed(ex); }
        return null;
    }

    /// <summary>Versão deste executável (o instalador), sem o 4º número.</summary>
    public static System.Version CurrentVersion => System.Version.Parse(Version);

    /// <summary>A instalação atual tem atalho na Área de Trabalho? (a atualização mantém como estava)</summary>
    public static bool HasDesktopShortcut => File.Exists(DesktopLink);

    public static void Launch(string dir)
    {
        var exe = Path.Combine(dir, ExeName);
        if (File.Exists(exe))
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = dir });
    }

    // ───────────────────────────── instalar ─────────────────────────────
    public static void Install(string dir, bool desktopShortcut, IProgress<(double, string)> p)
    {
        var self = Environment.ProcessPath ?? throw new InvalidOperationException(L.T("Não foi possível localizar o executável."));
        var exe = Path.Combine(dir, ExeName);

        p.Report((2, L.T("Verificando…")));
        var previousDir = ReadInstallDir();
        var previousVersion = ReadInstalledVersion();
        CloseRunningApp(dir);
        if (previousDir != null && !SameDir(previousDir, dir)) CloseRunningApp(previousDir);
        Directory.CreateDirectory(dir);

        // 1) copia este executável (0–85%)
        if (!self.Equals(exe, StringComparison.OrdinalIgnoreCase))
        {
            var tmp = exe + ".new";
            using (var src = new FileStream(self, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[1 << 20];
                long total = Math.Max(1, src.Length), done = 0;
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, n);
                    done += n;
                    p.Report((2 + 83.0 * done / total, L.T("Copiando arquivos…")));
                }
            }
            File.Move(tmp, exe, overwrite: true);
        }

        // Versões antigas tinham um Uninstall.exe enorme (o instalador inteiro copiado) e arquivos soltos.
        TryDelete(Path.Combine(dir, LegacyUninstallExe));
        foreach (var old in new[] { "DeepUninstaller.pdb", "DeepUninstaller.Core.pdb" }) TryDelete(Path.Combine(dir, old));

        // Instalado antes em outra pasta: sem isso, a cópia antiga ficava esquecida lá (e o registro apontava só para a nova).
        if (previousDir != null && !SameDir(previousDir, dir))
        {
            p.Report((87, L.T("Removendo a versão da pasta antiga…")));
            foreach (var f in new[] { ExeName, LegacyUninstallExe, "DeepUninstaller.pdb", "DeepUninstaller.Core.pdb" })
                TryDelete(Path.Combine(previousDir, f));
            try { if (Directory.Exists(previousDir) && !Directory.EnumerateFileSystemEntries(previousDir).Any()) Directory.Delete(previousDir); }
            catch (Exception ex) { Log.Swallowed(ex); }
        }

        // 2) atalhos
        p.Report((90, L.T("Criando atalhos…")));
        CreateShortcut(StartMenuLink, exe, dir);
        if (desktopShortcut) CreateShortcut(DesktopLink, exe, dir);
        else TryDelete(DesktopLink);

        // 3) botão direito e abertura com o Windows. Instalação nova liga o menu; atualização respeita o que a pessoa escolheu.
        try
        {
            if (previousDir == null || previousVersion < new System.Version(1, 3, 0) || ShellIntegration.IsMenuRegistered) ShellIntegration.RegisterMenu(exe, L.T("Desinstalar com DeepUninstaller"));
            if (ShellIntegration.IsAutoStart) ShellIntegration.SetAutoStart(true, exe);   // a pasta pode ter mudado
        }
        catch (Exception ex) { Log.Warn("Integração com o Windows falhou", ex); }

        // 4) registro em "Aplicativos instalados" — o desinstalador é o próprio programa
        p.Report((97, L.T("Registrando no Windows…")));
        using (var k = Registry.LocalMachine.CreateSubKey(RegKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", Version);
            k.SetValue("Publisher", AppName);
            k.SetValue("DisplayIcon", exe);
            k.SetValue("InstallLocation", dir);
            k.SetValue("UninstallString", $"\"{exe}\" --uninstall");
            k.SetValue("QuietUninstallString", $"\"{exe}\" --uninstall --silent");
            k.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        Log.Info($"DeepUninstaller {Version} instalado em {dir}");
        p.Report((100, L.T("Concluído")));
    }

    // ───────────────────────────── desinstalar ─────────────────────────────
    /// <returns>Avisos para mostrar ao usuário (bloqueios que não puderam ser desfeitos etc.).</returns>
    public static List<string> Uninstall(string dir, bool purgeData, IProgress<(double, string)> p)
    {
        var warnings = new List<string>();
        p.Report((5, L.T("Verificando…")));
        CloseRunningApp(dir);

        // Os bloqueios de processo são configurações do Windows (IFEO, serviços, tarefas, inicialização): sem o
        // DeepUninstaller ninguém saberia por que aqueles programas não abrem mais. Sempre desfaz.
        p.Report((15, L.T("Desfazendo os bloqueios de processos…")));
        try
        {
            var errors = ProcessBlocker.RestoreAll();
            if (errors.Count > 0)
            {
                warnings.Add(L.T("Alguns bloqueios de processos não puderam ser desfeitos:"));
                warnings.AddRange(errors.Take(10).Select(e => "• " + e));
            }
        }
        catch (Exception ex) { warnings.Add(L.T("Não foi possível desfazer os bloqueios de processos: ") + ex.Message); Log.Error("RestoreAll falhou", ex); }

        p.Report((30, L.T("Removendo atalhos…")));
        TryDelete(StartMenuLink);
        TryDelete(DesktopLink);
        ShellIntegration.RemoveAll();

        p.Report((45, L.T("Removendo arquivos…")));
        // remove só o que o instalador criou — nunca a pasta inteira às cegas
        var self = Environment.ProcessPath ?? "";
        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.GetFiles(dir))
            {
                if (Path.GetFullPath(f).Equals(self, StringComparison.OrdinalIgnoreCase)) continue;
                TryDelete(f);
            }
        }

        p.Report((60, L.T("Limpando o registro…")));
        try { Registry.LocalMachine.DeleteSubKeyTree(RegKey, false); } catch (Exception ex) { Log.Swallowed(ex); }

        // registrado antes de apagar os dados (senão o log recriaria a pasta)
        Log.Info("DeepUninstaller desinstalado" + (purgeData ? " (apagando dados)" : ""));
        if (purgeData)
        {
            p.Report((70, L.T("Apagando a quarentena em todas as unidades…")));
            try
            {
                var scheduled = QuarantineManager.PurgeEverything();
                if (scheduled > 0) warnings.Add(L.F($"{scheduled} arquivo(s) da quarentena estavam em uso e serão apagados na próxima reinicialização."));
            }
            catch (Exception ex) { warnings.Add(L.T("Parte da quarentena não pôde ser apagada: ") + ex.Message); }

            p.Report((85, L.T("Apagando dados…")));
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppName);
            try { if (Directory.Exists(data)) QuarantineManager.ForceDelete(data); }
            catch (Exception ex) { warnings.Add(L.T("Parte dos dados não pôde ser apagada: ") + ex.Message); }
        }

        // o executável não consegue apagar a si mesmo: um cmd oculto faz isso depois que ele fechar
        p.Report((95, L.T("Finalizando…")));
        if (self.Length > 0 && PathUtil.IsStrictlyUnder(self, dir))
        {
            var cmd = $"/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{self}\" & rmdir \"{dir}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", cmd) { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        }
        p.Report((100, L.T("Concluído")));
        return warnings;
    }

    // ───────────────────────────── auxiliares ─────────────────────────────
    static void CloseRunningApp(string dir)
    {
        var exe = Path.Combine(dir, ExeName);
        foreach (var proc in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
        {
            try
            {
                if (proc.Id == Environment.ProcessId) continue;
                if (!string.Equals(proc.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) continue;
                if (!proc.CloseMainWindow() || !proc.WaitForExit(4000)) { proc.Kill(); proc.WaitForExit(4000); }
            }
            catch (Exception ex) { Log.Swallowed(ex); /* sem acesso: a cópia dos arquivos vai avisar se estiver em uso */ }
        }
    }

    static bool SameDir(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'),StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    static void TryDelete(string path) { try { File.Delete(path); } catch (Exception ex) { Log.Swallowed(ex); } }

    static void CreateShortcut(string lnk, string target, string workDir)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException(L.T("WScript.Shell indisponível."));
        dynamic sh = Activator.CreateInstance(t)!;
        try
        {
            dynamic s = sh.CreateShortcut(lnk);
            s.TargetPath = target;
            s.WorkingDirectory = workDir;
            s.IconLocation = target + ",0";
            s.Description = AppName;
            s.Save();
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sh); }
    }
}
