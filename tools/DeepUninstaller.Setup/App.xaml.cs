using System.Windows;

namespace DeepUninstaller.Setup;

public partial class App : Application
{
    /// <summary>true quando o executável foi iniciado como desinstalador (/uninstall).</summary>
    public static bool UninstallMode { get; private set; }
    public static bool Silent { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        UninstallMode = e.Args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) ||
                        Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "")
                            .Equals("Uninstall", StringComparison.OrdinalIgnoreCase);
        Silent = e.Args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
                                 a.Equals("/silent", StringComparison.OrdinalIgnoreCase));
        base.OnStartup(e);
    }
}
