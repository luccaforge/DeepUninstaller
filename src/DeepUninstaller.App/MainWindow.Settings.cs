using System.Windows;
using System.Windows.Controls;
using DeepUninstaller.App.Setup;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.App;

/// <summary>Página "Configurações", ícone perto do relógio e o que chega do botão direito do Explorer.</summary>
public partial class MainWindow
{
    private bool _loadingSettings;
    private bool _exiting, _trayHintShown;
    private TrayIcon? _tray;

    private void LoadSettingsPage()
    {
        _loadingSettings = true;
        var s = App.Settings;
        (s.Language switch { "pt" => LangPt, "en" => LangEn, _ => LangAuto }).IsChecked = true;
        TrayBox.IsChecked = s.MinimizeToTray;
        AutoStartBox.IsChecked = ShellIntegration.IsAutoStart;
        MenuBox.IsChecked = ShellIntegration.IsMenuRegistered;
        // Tarefa, menu do botão direito: gravados para o PC inteiro, só com administrador. Com a conta de outra pessoa elevando, a tarefa abriria na sessão errada.
        MenuBox.IsEnabled = App.IsAdmin;
        AutoStartBox.IsEnabled = App.IsAdmin && !UserContext.IsOtherUser;
        RestorePointBox.IsChecked = s.RestorePoint;
        SettingsBackupBox.Text = s.EffectiveBackupFolder;
        ExtraFoldersText.Text = s.ExtraFolders.Count == 0 ? L.T("Nenhuma. As pastas comuns já são vasculhadas.") : string.Join("\n", s.ExtraFolders);
        OnlineBox.IsChecked = s.OnlineEnabled;
        UpdateBox.IsChecked = !s.UpdatePromptDisabled;
        UpdateBox.IsEnabled = s.OnlineEnabled;
        UpdateOnlineHint();
        _loadingSettings = false;
    }

    private void Lang_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || sender is not RadioButton { Tag: string tag }) return;
        App.Settings.Language = tag.Length == 0 ? null : tag;
        App.Settings.Save();
        // Bilíngue de propósito: quem trocou pode não ler o idioma atual.
        Dialog.Info(this, "Idioma / Language", L.T("Feche e abra o DeepUninstaller para mudar o idioma.\nRestart DeepUninstaller to change the language."));
    }

    private void RestorePoint_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        App.Settings.RestorePoint = RestorePointBox.IsChecked == true;
        App.Settings.Save();
    }

    private void Menu_Changed(object sender, RoutedEventArgs e) => TrySetting(() =>
    {
        if (MenuBox.IsChecked == true) ShellIntegration.RegisterMenu(Environment.ProcessPath!, L.T("Desinstalar com DeepUninstaller"));
        else ShellIntegration.UnregisterMenu();
    });

    private void AutoStart_Changed(object sender, RoutedEventArgs e) => TrySetting(() =>
    {
        ShellIntegration.SetAutoStart(AutoStartBox.IsChecked == true, Environment.ProcessPath!);
        // Abrir escondido só faz sentido se fechar a janela também voltar para lá.
        if (AutoStartBox.IsChecked == true && !App.Settings.MinimizeToTray) { App.Settings.MinimizeToTray = true; App.Settings.Save(); UpdateTray(); }
    });

    private void TrySetting(Action apply)
    {
        if (_loadingSettings) return;
        try { apply(); }
        catch (Exception ex)
        {
            Log.Warn("Não foi possível mudar a configuração", ex);
            Dialog.Info(this, L.T("Não consegui mudar"), ex.Message, DialogKind.Warning);
        }
        LoadSettingsPage();   // mostra o que ficou valendo de verdade
    }

    private void SettingsBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("Pasta para os backups") };
        if (System.IO.Directory.Exists(SettingsBackupBox.Text)) dlg.InitialDirectory = SettingsBackupBox.Text;
        if (dlg.ShowDialog(this) != true) return;
        App.Settings.BackupFolder = dlg.FolderName;
        App.Settings.Save();
        LoadSettingsPage();
    }

    // ---------------- Perto do relógio ----------------

    private void Tray_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        App.Settings.MinimizeToTray = TrayBox.IsChecked == true;
        App.Settings.Save();
        UpdateTray();
    }

    private void UpdateTray()
    {
        if (App.Settings.MinimizeToTray || !IsVisible)
        {
            _tray ??= new TrayIcon(ShowFromTray, ExitApp, on =>
            {
                App.Settings.AutoMonitor = on;
                App.Settings.Save();
                _loadingAutoMon = true; AutoMonBox.IsChecked = on; _loadingAutoMon = false;
                UpdateAutoMonHint();
            });
            _tray.Visible = true;
        }
        else if (_tray != null) _tray.Visible = false;
    }

    /// <summary>Aberto junto com o Windows: só o ícone perto do relógio e o monitor.</summary>
    public void StartHidden()
    {
        UpdateTray();
        StartWatcher();
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false;   // o Windows às vezes só pisca a janela na barra de tarefas
        UpdateTray();
    }

    private void ExitApp()
    {
        if (OwnedWindows.Count > 0) { ShowFromTray(); return; }   // tem uma remoção aberta: não derruba no meio
        _exiting = true;
        Application.Current.Shutdown();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_exiting && App.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            UpdateTray();
            if (!_trayHintShown) _tray?.Balloon(L.T("O DeepUninstaller continua aqui"), L.T("Ele percebe instalações com a janela fechada. Para sair, clique com o botão direito no ícone."));
            _trayHintShown = true;
        }
        base.OnClosing(e);
    }

    // ---------------- Botão direito do Explorer ----------------

    /// <summary>Outra abertura do programa: mostra esta janela e abre a remoção do que foi clicado.</summary>
    public async void ShowFromOutside(string? path)
    {
        try
        {
            ShowFromTray();
            if (string.IsNullOrWhiteSpace(path)) return;
            if (_firstLoad is null) { _pendingPath = path; return; }   // ainda abrindo: a carga inicial cuida disso
            await OpenPathAsync(path);
        }
        catch (Exception ex) { App.LogCrash(ex); }
    }

    private async Task OpenPathAsync(string path)
    {
        if (_firstLoad != null) await _firstLoad;   // precisa da lista de programas
        var busy = OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsVisible);
        if (busy != null) { busy.Activate(); Dialog.Info(busy, L.T("Termine esta primeiro"), L.T("Já há uma remoção aberta. Conclua ou feche-a antes de começar outra.")); return; }

        var apps = _items.Select(i => i.App).ToList();
        InstalledApp? found;
        IsEnabled = false;
        try { found = AppLocator.Find(path, apps) ?? AppLocator.AsLoose(path); }
        finally { IsEnabled = true; }
        if (found is null)
        {
            Dialog.Info(this, L.T("Não reconheci este programa"),
                L.F($"{path}\n\nNão achei nenhum programa instalado que use este item, e ele não pode ser tratado como programa solto (pasta do sistema, sua ou sem executável dentro)."), DialogKind.Warning);
            return;
        }
        var item = _items.FirstOrDefault(i => i.App == found);
        if (item is null) { item = new AppItem(found); await Task.Run(item.LoadImages); }
        await OpenUninstall(item);
    }
}
