using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using DeepUninstaller.App.Setup;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>
/// Um executável, quatro modos:
///   DeepUninstaller.exe [--tray]                 janela principal (--tray: só o ícone perto do relógio)
///   DeepUninstaller.exe --uninstall-path "X"     janela principal, já na remoção do programa dono de X (botão direito)
///   DeepUninstaller-Setup.exe  (ou --install)    instalador
///   DeepUninstaller.exe --uninstall [--silent]   desinstala o próprio DeepUninstaller
///   DeepUninstaller.exe --remove "Nome" [...]    remove um programa sem janela (scripts) — veja HeadlessRemoval.Usage
/// </summary>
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

    /// <summary>Arquivo de log do dia (erros inesperados também vão para lá).</summary>
    public static string CrashLog => System.IO.Path.Combine(Log.Folder, $"{DateTime.Now:yyyy-MM-dd}.log");

    public static void LogCrash(Exception? ex) => Log.Error("Erro inesperado", ex);

    private static bool HasArg(StartupEventArgs e, params string[] names) =>
        e.Args.Any(a => names.Any(n => a.Equals(n, StringComparison.OrdinalIgnoreCase)));

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Settings = AppSettings.Load();
        L.Use(Settings.Language);   // antes de qualquer texto: vale também para o instalador e o modo sem janela
        DispatcherUnhandledException += (_, ex) =>
        {
            LogCrash(ex.Exception);
            MessageBox.Show(L.T("Erro inesperado:\n\n") + ex.Exception.Message + L.T("\n\nDetalhes salvos em ") + CrashLog, "DeepUninstaller", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => LogCrash(ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { LogCrash(ex.Exception); ex.SetObserved(); };

        var silent = HasArg(e, "--silent", "/S", "/silent");
        var exeName = System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");

        // ── remoção sem janela ──
        if (HasArg(e, "--remove", "/remove"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            AttachConsole(ATTACH_PARENT_PROCESS);
            var output = Console.Out;
            var opts = HeadlessRemoval.Parse(e.Args);
            if (opts is null) { output.WriteLine(HeadlessRemoval.Usage); Shutdown(HeadlessRemoval.ExitError); return; }
            var code = await HeadlessRemoval.RunAsync(opts, output);
            output.Flush();
            Shutdown(code);
            return;
        }

        // ── desinstalar / instalar o próprio DeepUninstaller ──
        var uninstall = HasArg(e, "--uninstall", "/uninstall") || exeName.Equals("Uninstall", StringComparison.OrdinalIgnoreCase);
        var install = !uninstall && (HasArg(e, "--install", "/install") || exeName.Contains("Setup", StringComparison.OrdinalIgnoreCase));
        if (uninstall || install)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var w = new SetupWindow(uninstall, silent);
            w.Closed += (_, _) => Shutdown(w.ExitCode);
            w.Show();
            return;
        }

        // ── janela principal ──
        var tray = HasArg(e, ShellIntegration.TrayArg);
        var at = Array.FindIndex(e.Args, a => a.Equals(ShellIntegration.MenuArg, StringComparison.OrdinalIgnoreCase));
        var path = at >= 0 && at + 1 < e.Args.Length ? e.Args[at + 1] : null;

        _single = SingleInstance.Acquire();
        if (_single is null)
        {
            if (!tray && !SingleInstance.Notify(path))
                MessageBox.Show(L.T("O DeepUninstaller já está aberto, mas não respondeu. Espere um pouco ou encerre-o pelo Gerenciador de Tarefas."), "DeepUninstaller", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        _ = Task.Run(() => { Log.Cleanup(); UpdateChecker.CleanUp(); });
        var main = new MainWindow(path);
        MainWindow = main;
        _single.Listen(p => Dispatcher.BeginInvoke(() => main.ShowFromOutside(p)));
        if (tray) main.StartHidden(); else main.Show();
    }

    private SingleInstance? _single;

    protected override void OnExit(ExitEventArgs e)
    {
        if (Log.SwallowedCount > 0) Log.Info($"Encerrando. {Log.SwallowedCount} erro(s) ignorado(s) nesta execução (defina DEEPUNINSTALLER_VERBOSE=1 para ver cada um).");
        _single?.Dispose();
        base.OnExit(e);
    }

    private const int ATTACH_PARENT_PROCESS = -1;
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
