using System.IO;
using System.Security;
using System.Text;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.App.Setup;

/// <summary>"Desinstalar com DeepUninstaller" no botão direito e abertura junto com o Windows.</summary>
static class ShellIntegration
{
    public const string MenuArg = "--uninstall-path";
    public const string TrayArg = "--tray";
    private const string Verb = "DeepUninstaller.Remove";
    private const string TaskName = @"\DeepUninstaller\Bandeja";

    // Programas (.exe), atalhos (.lnk) e pastas.
    private static readonly string[] Classes = { @"SystemFileAssociations\.exe", "lnkfile", "Directory" };

    public static bool IsMenuRegistered
    {
        get { using var k = Registry.LocalMachine.OpenSubKey($@"Software\Classes\{Classes[0]}\shell\{Verb}"); return k != null; }
    }

    public static void RegisterMenu(string exe, string text)
    {
        foreach (var c in Classes)
        {
            using var k = Registry.LocalMachine.CreateSubKey($@"Software\Classes\{c}\shell\{Verb}");
            k.SetValue("", text);
            k.SetValue("Icon", $"\"{exe}\",0");
            k.SetValue("MultiSelectModel", "Single");
            using var cmd = k.CreateSubKey("command");
            cmd.SetValue("", $"\"{exe}\" {MenuArg} \"%1\"");
        }
    }

    public static void UnregisterMenu()
    {
        foreach (var c in Classes)
            try { Registry.LocalMachine.DeleteSubKeyTree($@"Software\Classes\{c}\shell\{Verb}", false); } catch (Exception ex) { Log.Swallowed(ex); }
    }

    public static bool IsAutoStart => File.Exists(Path.Combine(KnownDirs.TasksDir, TaskName.TrimStart('\\')));

    /// <summary>
    /// O programa precisa de administrador, e o Windows não abre programas assim pela pasta Inicializar. Uma tarefa agendada ao entrar resolve,
    /// sem perguntar nada a cada vez. Só quem é administrador consegue criá-la ou alterá-la.
    /// </summary>
    public static void SetAutoStart(bool on, string exe)
    {
        if (!on)
        {
            if (IsAutoStart) Check(ProcUtil.Run("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F", 15000));
            return;
        }
        var user = SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name);
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Author>DeepUninstaller</Author></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT20S</Delay></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>{TrayArg}</Arguments></Exec></Actions>
            </Task>
            """;
        var file = Path.Combine(KnownDirs.Ensure(KnownDirs.DataRoot), $"tarefa-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            Check(ProcUtil.Run("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{file}\" /F", 15000));
        }
        finally { try { File.Delete(file); } catch (Exception ex) { Log.Swallowed(ex); } }
    }

    private static void Check((int exit, string output) r) { if (r.exit != 0) throw new IOException(r.output.Trim()); }

    /// <summary>Desfaz tudo (ao desinstalar o DeepUninstaller).</summary>
    public static void RemoveAll()
    {
        UnregisterMenu();
        try { SetAutoStart(false, ""); } catch (Exception ex) { Log.Swallowed(ex); }
    }
}
