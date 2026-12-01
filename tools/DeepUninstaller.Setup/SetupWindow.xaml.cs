using DeepUninstaller.Core.Util;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace DeepUninstaller.Setup;

public partial class SetupWindow : Window
{
    enum Stage { Welcome, Working, Done }

    Stage _stage = Stage.Welcome;
    string _installDir = Installer.DefaultDir;
    bool _uninstall = App.UninstallMode;

    public SetupWindow()
    {
        InitializeComponent();
        VersionText.Text = "v" + Installer.Version;
        if (_uninstall)
        {
            if (Installer.ReadInstallDir() is { } dir) _installDir = dir;
            WelcomeTitle.Text = "Desinstalar";
            WelcomeSub.Text = "O DeepUninstaller será removido deste computador.";
            InstallOptions.Visibility = Visibility.Collapsed;
            UninstallOptions.Visibility = Visibility.Visible;
            MainBtn.Content = "Desinstalar";
        }
        else
        {
            if (Installer.ReadInstallDir() is { } dir) _installDir = dir;
            PathText.Text = _installDir;
        }
        Loaded += (_, _) => { if (App.Silent) Main_Click(this, new RoutedEventArgs()); };
    }

    void Drag(object s, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) try { DragMove(); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }

    void Close_Click(object s, RoutedEventArgs e)
    {
        if (_stage == Stage.Working) return; // não fecha no meio da operação
        Close();
    }

    void Browse_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Escolha a pasta de instalação", InitialDirectory = _installDir };
        if (dlg.ShowDialog(this) == true)
        {
            _installDir = Installer.NormalizeDir(dlg.FolderName);
            PathText.Text = _installDir;
        }
    }

    async void Main_Click(object s, RoutedEventArgs e)
    {
        if (_stage == Stage.Done)
        {
            if (!_uninstall && LaunchCheck.IsChecked == true) Installer.Launch(_installDir);
            Close();
            return;
        }
        if (_stage != Stage.Welcome) return;

        ErrorText.Visibility = Visibility.Collapsed;
        _stage = Stage.Working;
        CloseBtn.Opacity = 0.3;
        PageWelcome.Visibility = Visibility.Collapsed;
        PageProgress.Visibility = Visibility.Visible;
        MainBtn.IsEnabled = false;
        ProgressTitle.Text = _uninstall ? "Desinstalando…" : "Instalando…";

        var progress = new Progress<(double pct, string msg)>(p =>
        {
            ProgressStatus.Text = p.msg;
            ProgressPct.Text = $"{(int)p.pct}%";
            Fill.Width = Track.ActualWidth * p.pct / 100.0;
        });

        try
        {
            if (_uninstall)
            {
                bool purge = PurgeCheck.IsChecked == true;
                await Task.Run(() => Installer.Uninstall(_installDir, purge, progress));
                DoneTitle.Text = "Removido";
                DoneSub.Text = "O DeepUninstaller foi desinstalado com sucesso.";
                LaunchCheck.Visibility = Visibility.Collapsed;
            }
            else
            {
                _installDir = Installer.NormalizeDir(_installDir);
                bool desktop = DesktopCheck.IsChecked == true;
                await Task.Run(() => Installer.Install(_installDir, desktop, progress));
                DoneSub.Text = "O DeepUninstaller foi instalado e está no Menu Iniciar.";
            }
            _stage = Stage.Done;
            PageProgress.Visibility = Visibility.Collapsed;
            PageDone.Visibility = Visibility.Visible;
            MainBtn.Content = "Concluir";
            MainBtn.IsEnabled = true;
            CloseBtn.Opacity = 1;
            if (App.Silent) Close();
        }
        catch (Exception ex)
        {
            _stage = Stage.Welcome;
            CloseBtn.Opacity = 1;
            PageProgress.Visibility = Visibility.Collapsed;
            PageWelcome.Visibility = Visibility.Visible;
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
            MainBtn.IsEnabled = true;
            MainBtn.Content = "Tentar novamente";
            if (App.Silent) Environment.Exit(1);
        }
    }
}
