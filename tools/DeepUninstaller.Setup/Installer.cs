using DeepUninstaller.Core.Util;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;

namespace DeepUninstaller.Setup;

/// <summary>Lógica de instalação e desinstalação (sem UI).</summary>
static class Installer
{
    const string AppName = "DeepUninstaller";
    const string ExeName = "DeepUninstaller.exe";
    const string UninstallExe = "Uninstall.exe";
    const string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeepUninstaller";

    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";

    public static string DefaultDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);

    static string StartMenuDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
    static string StartMenuLink => Path.Combine(StartMenuDir, AppName + ".lnk");
    static string DesktopLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), AppName + ".lnk");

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

    public static void Launch(string dir)
    {
        var exe = Path.Combine(dir, ExeName);
        if (File.Exists(exe))
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = dir });
    }

    // ───────────────────────────── instalar ─────────────────────────────
    public static void Install(string dir, bool desktopShortcut, IProgress<(double, string)> p)
    {
        using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
            ?? throw new InvalidOperationException("Pacote de instalação não encontrado neste executável.");

        p.Report((2, "Verificando…"));
        CloseRunningApp(dir);
        Directory.CreateDirectory(dir);

        // 1) extrair os arquivos do programa (0–85%)
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
        long total = zip.Entries.Sum(e => e.Length), done = 0;
        var buf = new byte[1 << 16];
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // pasta
            var target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
            if (!target.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Pacote inválido."); // zip-slip
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            p.Report((2 + 83.0 * done / Math.Max(1, total), "Copiando arquivos…"));
            using var src = entry.Open();
            using var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                dst.Write(buf, 0, n);
                done += n;
                p.Report((2 + 83.0 * done / Math.Max(1, total), "Copiando arquivos…"));
            }
        }

        // 2) desinstalador
        p.Report((88, "Criando desinstalador…"));
        var self = Environment.ProcessPath!;
        var uninst = Path.Combine(dir, UninstallExe);
        if (!self.Equals(uninst, StringComparison.OrdinalIgnoreCase)) File.Copy(self, uninst, true);

        // 3) atalhos
        p.Report((93, "Criando atalhos…"));
        var exe = Path.Combine(dir, ExeName);
        CreateShortcut(StartMenuLink, exe, dir);
        if (desktopShortcut) CreateShortcut(DesktopLink, exe, dir);
        else TryDelete(DesktopLink);

        // 4) registro em "Aplicativos instalados"
        p.Report((97, "Registrando no Windows…"));
        using (var k = Registry.LocalMachine.CreateSubKey(RegKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", Version);
            k.SetValue("Publisher", AppName);
            k.SetValue("DisplayIcon", exe);
            k.SetValue("InstallLocation", dir);
            k.SetValue("UninstallString", $"\"{uninst}\" /uninstall");
            k.SetValue("QuietUninstallString", $"\"{uninst}\" /uninstall /S");
            k.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        p.Report((100, "Concluído"));
    }

    // ───────────────────────────── desinstalar ─────────────────────────────
    public static void Uninstall(string dir, bool purgeData, IProgress<(double, string)> p)
    {
        p.Report((5, "Verificando…"));
        CloseRunningApp(dir);

        p.Report((25, "Removendo atalhos…"));
        TryDelete(StartMenuLink);
        TryDelete(DesktopLink);

        p.Report((45, "Removendo arquivos…"));
        // remove só o que o instalador criou — nunca a pasta inteira às cegas
        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.GetFiles(dir))
            {
                if (Path.GetFileName(f).Equals(UninstallExe, StringComparison.OrdinalIgnoreCase)) continue;
                TryDelete(f);
            }
        }

        p.Report((70, "Limpando o registro…"));
        try { Registry.LocalMachine.DeleteSubKeyTree(RegKey, false); } catch (Exception swallowed) { Log.Swallowed(swallowed); }

        if (purgeData)
        {
            p.Report((85, "Apagando dados…"));
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppName);
            try { if (Directory.Exists(data)) Directory.Delete(data, true); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }

        // o Uninstall.exe não consegue apagar a si mesmo: um cmd oculto faz isso depois que ele fechar
        p.Report((95, "Finalizando…"));
        var self = Path.Combine(dir, UninstallExe);
        var cmd = $"/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{self}\" & rmdir \"{dir}\"";
        Process.Start(new ProcessStartInfo("cmd.exe", cmd) { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        p.Report((100, "Concluído"));
    }

    // ───────────────────────────── auxiliares ─────────────────────────────
    static void CloseRunningApp(string dir)
    {
        var exe = Path.Combine(dir, ExeName);
        foreach (var proc in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
        {
            try
            {
                if (!string.Equals(proc.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) continue;
                if (!proc.CloseMainWindow() || !proc.WaitForExit(4000)) { proc.Kill(); proc.WaitForExit(4000); }
            }
            catch { /* sem acesso: a cópia dos arquivos vai avisar se estiver em uso */ }
        }
    }

    static void TryDelete(string path) { try { File.Delete(path); } catch (Exception swallowed) { Log.Swallowed(swallowed); } }

    static void CreateShortcut(string lnk, string target, string workDir)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell indisponível.");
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
