using System.Windows;
using System.Windows.Input;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.App.Setup;

/// <summary>Instalador e desinstalador do próprio DeepUninstaller (DeepUninstaller.exe --install / --uninstall).</summary>
public partial class SetupWindow : Window
{
    enum Stage { Welcome, Working, Done }

    Stage _stage = Stage.Welcome;
    string _installDir = Installer.DefaultDir;
    readonly bool _uninstall;
    readonly bool _silent;
    /// <summary>Pasta onde o DeepUninstaller já está instalado (null = não instalado).</summary>
    readonly string? _existingDir;
    bool _updating;

    /// <summary>Código de saída para o modo silencioso (0 = ok).</summary>
    public int ExitCode { get; private set; }

    public SetupWindow(bool uninstall, bool silent)
    {
        _uninstall = uninstall;
        _silent = silent;
        InitializeComponent();
        VersionText.Text = "v" + Installer.Version;
        _existingDir = Installer.ReadInstallDir();
        if (_existingDir != null) _installDir = _existingDir;
        if (_uninstall)
        {
            WelcomeTitle.Text = L.T("Desinstalar");
            WelcomeSub.Text = L.T("O DeepUninstaller será removido deste computador. Os bloqueios de processos feitos por ele serão desfeitos.");
            InstallOptions.Visibility = Visibility.Collapsed;
            UninstallOptions.Visibility = Visibility.Visible;
            MainBtn.Content = L.T("Desinstalar");
        }
        else
        {
            PathText.Text = _installDir;
            if (_existingDir != null) ShowExistingInstall(_existingDir);
        }
        if (_silent) { ShowActivated = false; WindowState = WindowState.Minimized; }
        // Silencioso com o programa já instalado = atualizar (mesma pasta, mesmos atalhos).
        Loaded += (_, _) => { if (_silent) { if (!_uninstall && _existingDir != null) Update_Click(this, new RoutedEventArgs()); else Main_Click(this, new RoutedEventArgs()); } };
    }

    static System.Version Norm(System.Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    /// <summary>Já instalado: mostra a versão e oferece "Atualizar" ao lado de "Instalar".</summary>
    void ShowExistingInstall(string dir)
    {
        var current = Norm(Installer.CurrentVersion);
        var installed = Installer.ReadInstalledVersion() is { } v ? Norm(v) : null;
        int cmp = installed == null ? 1 : current.CompareTo(installed);

        InstalledInfo.Visibility = Visibility.Visible;
        InstalledTitle.Text = installed == null ? L.T("O DeepUninstaller já está instalado neste computador")
            : cmp > 0 ? L.F($"Versão {installed} instalada — esta é a {current}")
            : cmp == 0 ? L.F($"A versão {current} já está instalada")
            : L.F($"Uma versão mais nova ({installed}) está instalada — esta é a {current}");
        InstalledDetail.Text = L.F($"Em {dir}. Atualizar mantém a pasta, os atalhos, as configurações, a quarentena e os bloqueios de processos. ") +
                               L.T("Para instalar em outra pasta, escolha abaixo e use “Instalar”.");
        UpdateBtn.Content = cmp > 0 ? L.T("Atualizar") : cmp == 0 ? L.T("Reparar") : L.T("Voltar para esta versão");
        UpdateBtn.Visibility = Visibility.Visible;
        // "Atualizar" vira a ação principal; "Instalar" continua ao lado, para quem quer outra pasta.
        MainBtn.Style = (Style)FindResource("GhostBtn");
        DesktopCheck.IsChecked = Installer.HasDesktopShortcut;
    }

    void Update_Click(object s, RoutedEventArgs e)
    {
        if (_stage != Stage.Welcome || _existingDir == null) return;
        _updating = true;
        _installDir = _existingDir;
        PathText.Text = _installDir;
        DesktopCheck.IsChecked = Installer.HasDesktopShortcut;   // mantém como estava
        Main_Click(s, e);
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
        var dlg = new OpenFolderDialog { Title = L.T("Escolha a pasta de instalação"), InitialDirectory = _installDir };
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
        UpdateBtn.IsEnabled = false;
        ProgressTitle.Text = _uninstall ? L.T("Desinstalando…") : _updating ? L.T("Atualizando…") : L.T("Instalando…");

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
                var warnings = await Task.Run(() => Installer.Uninstall(_installDir, purge, progress));
                DoneTitle.Text = "Removido";
                DoneSub.Text = L.T("O DeepUninstaller foi desinstalado com sucesso.") + (warnings.Count > 0 ? "\n\n" + string.Join("\n", warnings) : "");
                LaunchCheck.Visibility = Visibility.Collapsed;
            }
            else
            {
                _installDir = Installer.NormalizeDir(_installDir);
                bool desktop = DesktopCheck.IsChecked == true;
                await Task.Run(() => Installer.Install(_installDir, desktop, progress));
                if (_updating) DoneTitle.Text = L.T("Atualizado");
                DoneSub.Text = _updating
                    ? L.F($"O DeepUninstaller foi atualizado para a versão {Installer.Version}. Suas configurações, a quarentena e os bloqueios foram mantidos.")
                    : L.T("O DeepUninstaller foi instalado e está no Menu Iniciar.");
            }
            _stage = Stage.Done;
            PageProgress.Visibility = Visibility.Collapsed;
            PageDone.Visibility = Visibility.Visible;
            MainBtn.Content = L.T("Concluir");
            MainBtn.Style = (Style)FindResource("PrimaryBtn");
            MainBtn.IsEnabled = true;
            UpdateBtn.Visibility = Visibility.Collapsed;
            CloseBtn.Opacity = 1;
            if (_silent) Close();
        }
        catch (Exception ex)
        {
            Log.Error(_uninstall ? "Falha ao desinstalar" : "Falha ao instalar", ex);
            _stage = Stage.Welcome;
            CloseBtn.Opacity = 1;
            PageProgress.Visibility = Visibility.Collapsed;
            PageWelcome.Visibility = Visibility.Visible;
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
            MainBtn.IsEnabled = true;
            UpdateBtn.IsEnabled = true;
            if (_updating) { UpdateBtn.Content = L.T("Tentar novamente"); MainBtn.Content = L.T("Instalar"); }
            else MainBtn.Content = L.T("Tentar novamente");
            _updating = false;
            if (_silent) { ExitCode = 1; Close(); }
        }
    }
}
