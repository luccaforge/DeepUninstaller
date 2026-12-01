using System.Security.Principal;
using DeepUninstaller.Core.Util;
using System.Windows;
using DeepUninstaller.Core.Actions;

namespace DeepUninstaller.App;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = new();

    public static bool IsAdmin
    {
        get
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }
    }

    public static string CrashLog => System.IO.Path.Combine(DeepUninstaller.Core.Util.KnownDirs.DataRoot, "erros.log");

    public static void LogCrash(Exception? ex)
    {
        try { System.IO.File.AppendAllText(CrashLog, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n"); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Settings = AppSettings.Load();
        DispatcherUnhandledException += (_, ex) =>
        {
            LogCrash(ex.Exception);
            MessageBox.Show("Erro inesperado:\n\n" + ex.Exception.Message + "\n\nDetalhes salvos em " + CrashLog, "DeepUninstaller", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => LogCrash(ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { LogCrash(ex.Exception); ex.SetObserved(); };
        // Limpa sessões antigas da quarentena em segundo plano.
        _ = Task.Run(() => { try { QuarantineManager.AutoPurge(Settings.AutoPurgeDays); } catch (Exception swallowed) { Log.Swallowed(swallowed); } });
    }
}
