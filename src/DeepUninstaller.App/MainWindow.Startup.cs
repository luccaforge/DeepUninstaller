using DeepUninstaller.Core.Util;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DeepUninstaller.Core.Processes;

namespace DeepUninstaller.App;

/// <summary>Uma linha da página "Inicialização".</summary>
public partial class StartupRow : ObservableObject
{
    public StartupItem S { get; }
    public StartupRow(StartupItem s) { S = s; }

    [ObservableProperty] private ImageSource? icon;
    [ObservableProperty] private bool canToggle = true;

    public string Name => S.Name;
    public bool Enabled => S.Enabled;
    public bool Broken => S.Broken;
    public bool HasFile => S.ExePath != null && File.Exists(S.ExePath);
    public string Command => S.Command ?? "";
    public string Detail => string.Join("  •  ", new[] { S.Publisher, S.Where, S.ExePath }.Where(x => !string.IsNullOrWhiteSpace(x)));
    public void Refresh() => OnPropertyChanged(string.Empty);
    public override string ToString() => $"{Name}, {(Enabled ? L.T("ligado") : L.T("desligado"))}";
}

/// <summary>Página "Inicialização": liga e desliga o que abre com o Windows, como o Gerenciador de Tarefas.</summary>
public partial class MainWindow
{
    private List<StartupRow> _startupRows = new();
    private string _startupFilter = "all";
    private bool _startupBusy;

    private async Task LoadStartupAsync()
    {
        if (_startupBusy) return;
        _startupBusy = true;
        if (_startupRows.Count == 0) StartupBusy.Visibility = Visibility.Visible;
        try
        {
            _startupRows = (await Task.Run(StartupManager.List)).Select(s => new StartupRow(s)).ToList();
            StartupList.ItemsSource = new ListCollectionView(_startupRows) { Filter = o => StartupMatches((StartupRow)o) };
            UpdateStartupCounts();
            foreach (var row in _startupRows)
                _ = Task.Run(() => AppIcons.ForExe(row.S.ExePath)).ContinueWith(t => { if (t.IsCompletedSuccessfully) Dispatcher.BeginInvoke(() => row.Icon = t.Result); });
        }
        catch (Exception ex) { App.LogCrash(ex); StartupStatus.Text = L.T("Não consegui ler a inicialização: ") + ex.Message; }
        finally { StartupBusy.Visibility = Visibility.Collapsed; _startupBusy = false; }
    }

    private bool StartupMatches(StartupRow r) => _startupFilter switch { "on" => r.Enabled, "off" => !r.Enabled, "broken" => r.Broken, _ => true };

    private void UpdateStartupCounts()
    {
        var on = _startupRows.Count(r => r.Enabled);
        StartupChipAll.Content = L.F($"Todos  {_startupRows.Count}");
        StartupChipOn.Content = L.F($"Ligados  {on}");
        StartupChipOff.Content = L.F($"Desligados  {_startupRows.Count - on}");
        StartupChipBroken.Content = L.F($"Quebrados  {_startupRows.Count(r => r.Broken)}");
        NavStartupCount.Text = on > 0 ? on.ToString() : "";
        StartupEmpty.Visibility = StartupList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartupFilter_Checked(object sender, RoutedEventArgs e)
    {
        _startupFilter = (sender as FrameworkElement)?.Tag as string ?? "all";
        if (StartupList?.ItemsSource is ListCollectionView v) { v.Refresh(); UpdateStartupCounts(); }
    }

    private async void StartupRefresh_Click(object sender, RoutedEventArgs e) => await LoadStartupAsync();

    private async void StartupToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: StartupRow row } box) return;
        var on = box.IsChecked == true;
        row.CanToggle = false;
        try
        {
            if (App.Settings.DryRun)
                StartupStatus.Text = L.F($"Modo simulação: {row.Name} seria {(on ? L.T("ligado") : L.T("desligado"))}, mas nada foi alterado.");
            else
            {
                await Task.Run(() => StartupManager.SetEnabled(row.S, on));
                StartupStatus.Text = on ? L.F($"{row.Name} vai abrir com o Windows.") : L.F($"{row.Name} não abre mais com o Windows. Vale a partir da próxima vez que você entrar.");
            }
        }
        catch (Exception ex) { App.LogCrash(ex); StartupStatus.Text = L.F($"Não consegui mudar {row.Name}: {ex.Message}"); }
        finally
        {
            row.CanToggle = true;
            // Clicar troca o valor local da chave; volta a mostrar o estado de verdade.
            box.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(StartupRow.Enabled)) { Mode = BindingMode.OneWay });
            row.Refresh();
            UpdateStartupCounts();
        }
    }

    private void StartupOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not StartupRow { HasFile: true } row) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.S.ExePath}\"") { UseShellExecute = true }); }
        catch (Exception ex) { App.LogCrash(ex); }
    }
}
