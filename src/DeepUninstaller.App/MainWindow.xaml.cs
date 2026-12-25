using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Monitor;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Orphans;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.App;

public partial class MainWindow : Window
{
    private List<AppItem> _items = new();
    private List<InstalledApp> _installed = new();
    private List<InstalledApp> _portable = new();
    private ICollectionView? _appsView, _gamesView;
    private Func<InstalledApp, bool> _sourceFilter = _ => true;
    private readonly OnlineEnricher _online = new();
    private CancellationTokenSource? _orphanCts;

    private static readonly (string label, Func<InstalledApp, bool> pred)[] SourceFilters =
    {
        (L.T("Todos"), _ => true),
        (L.T("Programas"), a => a.Source is AppSource.Programa or AppSource.Msi),
        (L.T("Soltos"), a => a.Source == AppSource.Portatil),
        ("Steam", a => a.Source == AppSource.Steam),
        ("Epic Games", a => a.Source == AppSource.Epic),
        ("GOG", a => a.Source == AppSource.Gog),
        ("EA app", a => a.Source == AppSource.Ea),
        ("Ubisoft", a => a.Source == AppSource.Ubisoft),
        ("Xbox", a => a.Source == AppSource.Xbox),
        ("Microsoft Store", a => a.Source == AppSource.Loja),
    };

    /// <summary>A primeira carga da lista de programas (null = ainda não começou).</summary>
    private Task? _firstLoad;
    private string? _pendingPath;

    /// <param name="path">Item clicado no Explorer com "Desinstalar com DeepUninstaller" (null = abertura normal).</param>
    public MainWindow(string? path = null)
    {
        _pendingPath = path;
        InitializeComponent();
        DryRunBox.IsChecked = App.Settings.DryRun;
        UpdateDryRunHint();
        PurgeDaysBox.Text = App.Settings.AutoPurgeDays.ToString();
        PurgeSavesBox.Text = App.Settings.AutoPurgeSavesDays.ToString();
        AdminBanner.Visibility = App.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        LoadSettingsPage();
        ProcSummaryBox.IsChecked = App.Settings.ProcSummaryMode;
        var ver = typeof(MainWindow).Assembly.GetName().Version;
        VersionText.Text = $"v{ver?.ToString(3) ?? "1.0.0"}  •  by Lucca Dev";
        TraceNameBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && MonStartBtn.IsEnabled) MonStart_Click(MonStartBtn, new RoutedEventArgs()); };
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        _loadingAutoMon = true;
        AutoMonBox.IsChecked = App.Settings.AutoMonitor;
        _loadingAutoMon = false;
        UpdateAutoMonHint();
        _watcher = new InstallWatcher(() => App.Settings.AutoMonitor);
        _watcher.Started += (_, e) => Dispatcher.Invoke(() => { MonStatus.Text = e.Message; RefreshMonitorState(); NotifyHidden(e.Message); });
        _watcher.Finished += (_, e) => Dispatcher.Invoke(() => { MonStatus.Text = e.Message; RefreshMonitorState(); LoadTraces(); NotifyHidden(e.Message); });
        Closed += (_, _) => { _watcher.Dispose(); _tray?.Dispose(); };
        Loaded += async (_, _) =>
        {
            if (_firstLoad != null) return;   // reaberta depois de ficar perto do relógio
            StartWatcher();
            UpdateTray();
            AskOnlineConsent();
            _firstLoad = LoadAppsAsync();
            await _firstLoad;
            LoadSessions();
            LoadTraces();
            RefreshMonitorState();
            _ = LoadBlockedAsync();
            if (_pendingPath is { } p) { _pendingPath = null; await OpenPathAsync(p); }
            await AskExpiredAsync();
            await CheckForUpdateAsync();
        };
    }

    private bool _watcherStarted;
    private void StartWatcher()
    {
        if (_watcherStarted) return;
        _watcherStarted = true;
        _watcher.Start();
    }

    private void NotifyHidden(string message) { if (!IsVisible) _tray?.Balloon(L.T("Monitor de instalação"), message); }

    // ---------------- Navegação ----------------

    /// <summary>Ctrl+F foca a busca da página atual; Esc limpa a busca focada.</summary>
    private void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var ctrl = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
        if (ctrl && e.Key == System.Windows.Input.Key.F)
        {
            var box = PageApps.IsVisible ? SearchBox : PageProcs.IsVisible ? ProcSearch : null;
            if (box != null) { box.Focus(); box.SelectAll(); e.Handled = true; }
        }
        else if (e.Key == System.Windows.Input.Key.Escape && e.OriginalSource is TextBox { Text.Length: > 0 } tb && (tb == SearchBox || tb == ProcSearch))
        {
            tb.Clear(); e.Handled = true;
        }
    }

    private void AdminBannerClose_Click(object sender, RoutedEventArgs e) => AdminBanner.Visibility = Visibility.Collapsed;

    private void SearchClear_Click(object sender, RoutedEventArgs e) { SearchBox.Clear(); SearchBox.Focus(); }

    private bool IsGamesPage => NavGames?.IsChecked == true;

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageApps is null) return;
        var apps = NavApps.IsChecked == true || NavGames.IsChecked == true;
        PageApps.Visibility = apps ? Visibility.Visible : Visibility.Collapsed;
        PageQuarantine.Visibility = NavQuarantine.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageOrphans.Visibility = NavOrphans.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageMonitor.Visibility = NavMonitor.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageProcs.Visibility = NavProcs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageProcBlock.Visibility = NavProcBlock.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageStartup.Visibility = NavStartup.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ProcsPageChanged();
        if (NavStartup.IsChecked == true) _ = LoadStartupAsync();
        if (NavSettings.IsChecked == true) LoadSettingsPage();
        if (apps)
        {
            AppsList.Visibility = IsGamesPage ? Visibility.Collapsed : Visibility.Visible;
            GamesList.Visibility = IsGamesPage ? Visibility.Visible : Visibility.Collapsed;
            PageTitle.Text = IsGamesPage ? L.T("Jogos") : L.T("Programas");
            BuildChips();
            Refilter();
        }
        if (NavQuarantine.IsChecked == true) LoadSessions();
        if (NavProcBlock.IsChecked == true) _ = LoadBlockedAsync();
    }

    // ---------------- Programas / Jogos ----------------

    private async Task LoadAppsAsync()
    {
        LoadingPanel.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        AppsList.ItemsSource = GamesList.ItemsSource = null;
        _portable = new();
        _installed = await Task.Run(InventoryService.LoadAll);
        _items = _installed.Select(NewItem).ToList();
        ApplyItems();
        UpdateBatchBar();
        LoadingPanel.Visibility = Visibility.Collapsed;

        // Ícones e capas em segundo plano
        var snapshot = _items;
        _ = Task.Run(() => Parallel.ForEach(snapshot, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => i.LoadImages()));

        // Programas soltos (pastas/exes sem instalação) chegam depois, para não atrasar a abertura.
        _ = LoadPortableAsync(_installed);
    }

    private void ApplyItems()
    {
        _appsView = new ListCollectionView(_items) { Filter = o => Matches((AppItem)o, games: false) };
        _gamesView = new ListCollectionView(_items) { Filter = o => Matches((AppItem)o, games: true) };
        ApplySort();
        AppsList.ItemsSource = _appsView;
        GamesList.ItemsSource = _gamesView;
        NavAppsCount.Text = _items.Count.ToString();
        NavGamesCount.Text = _items.Count(i => i.IsGame).ToString();
        BuildChips();
        Refilter();
    }

    private async Task LoadPortableAsync(List<InstalledApp> installed)
    {
        try
        {
            var extra = App.Settings.ExtraFolders.ToList();
            var portable = await Task.Run(() => PortableInventory.Load(installed, extra));
            if (!ReferenceEquals(installed, _installed)) return;   // a lista foi recarregada enquanto isso
            _portable = portable;
            var newItems = portable.Select(NewItem).ToList();
            _items = _items.Concat(newItems).ToList();
            ApplyItems();
            _ = Task.Run(() => Parallel.ForEach(newItems, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => i.LoadImages()));
        }
        catch (Exception ex) { App.LogCrash(ex); }
        finally { _ = FetchMissingIconsAsync(); }
    }

    /// <summary>Ícones da internet para os programas que não têm nenhum (no máximo 60 por vez; cacheados em disco).</summary>
    private async Task FetchMissingIconsAsync()
    {
        if (!App.Settings.OnlineEnabled) return;
        try
        {
            await Task.Delay(3000);   // deixa os ícones locais terminarem primeiro
            var missing = _items.Where(i => !i.HasIcon && !i.App.IsGame).Take(60).ToList();
            foreach (var item in missing)
            {
                if (!App.Settings.OnlineEnabled) return;
                var path = await _online.GetIconAsync(item.App, CancellationToken.None);
                if (path != null) item.SetOnlineIcon(path);
            }
        }
        catch (Exception ex) { App.LogCrash(ex); }
    }

    // ---------------- Internet ----------------

    private void AskOnlineConsent()
    {
        if (App.Settings.OnlineConsentShown) return;
        var ok = Dialog.Confirm(this, L.T("Consultar a internet?"),
            L.T("O DeepUninstaller pode consultar sites públicos (Wikidata e uma lista pública de saves de jogos, feita a partir do PCGamingWiki) para identificar melhor os programas, achar saves de jogos e baixar ícones.\n\n") +
            L.T("• Só o NOME do programa é enviado (ex.: “Project Zomboid”).\n") +
            L.T("• Nenhum caminho, arquivo, usuário ou dado do seu PC sai daqui.\n") +
            L.T("• Tudo fica em cache e funciona offline depois.\n\n") +
            L.T("Você pode desligar quando quiser em Configurações."),
            L.T("Ligar"), L.T("Agora não"), DialogKind.Question);
        App.Settings.OnlineEnabled = ok;
        App.Settings.OnlineConsentShown = true;
        App.Settings.Save();
        LoadSettingsPage();
    }

    private void Online_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        App.Settings.OnlineEnabled = OnlineBox.IsChecked == true;
        App.Settings.OnlineConsentShown = true;
        App.Settings.Save();
        LoadSettingsPage();
        if (App.Settings.OnlineEnabled) _ = FetchMissingIconsAsync();
    }

    private void UpdateOnlineHint() => OnlineHint.Text = OnlineBox.IsChecked == true
        ? L.T("Só o nome do programa é enviado. Ajuda a achar saves e ícones.")
        : L.T("Desligado: tudo é feito só com o que há no seu PC, sem nenhum acesso à internet.");

    private void ClearOnline_Click(object sender, RoutedEventArgs e)
    {
        var size = _online.Cache.SizeBytes;
        if (!Dialog.Confirm(this, L.T("Limpar o cache da internet?"), L.F($"Apaga a lista de saves e os ícones baixados ({Format.Bytes(size)}). Eles serão baixados de novo quando precisar."), L.T("Limpar"), kind: DialogKind.Warning)) return;
        _online.Cache.Clear();
        Dialog.Info(this, L.T("Pronto"), L.T("Cache da internet apagado."), DialogKind.Success);
    }

    private async void ExtraFolders_Click(object sender, RoutedEventArgs e)
    {
        var current = App.Settings.ExtraFolders;
        var dlg = new OpenFolderDialog
        {
            Title = current.Count == 0 ? L.T("Pasta extra para procurar programas soltos") : L.T("Escolha uma pasta para ADICIONAR (ou uma já adicionada para REMOVER)"),
        };
        if (dlg.ShowDialog(this) != true) return;
        var folder = dlg.FolderName;
        var existing = current.FirstOrDefault(f => f.Equals(folder, StringComparison.OrdinalIgnoreCase));
        if (existing != null) { current.Remove(existing); }
        else current.Add(folder);
        App.Settings.Save();
        Dialog.Info(this, existing != null ? L.T("Pasta removida") : L.T("Pasta adicionada"),
            (existing != null ? L.F($"{folder} não será mais vasculhada.") : L.F($"{folder} será vasculhada atrás de programas soltos.")) +
            L.T("\n\nPastas extras agora: ") + (current.Count == 0 ? L.T("nenhuma") : "\n" + string.Join("\n", current)), DialogKind.Success);
        LoadSettingsPage();
        await LoadAppsAsync();
    }

    // ---------------- Sobras de programas já removidos ----------------

    private async void OrphanScan_Click(object sender, RoutedEventArgs e)
    {
        if (_orphanCts != null) { _orphanCts.Cancel(); return; }   // segundo clique = cancelar
        _orphanCts = new CancellationTokenSource();
        var token = _orphanCts.Token;
        OrphanScanText.Text = L.T("Cancelar busca");
        OrphanBusyPanel.Visibility = Visibility.Visible;
        OrphansEmpty.Visibility = Visibility.Collapsed;
        OrphansList.ItemsSource = null;
        NavOrphansCount.Text = "";
        var found = new System.Collections.ObjectModel.ObservableCollection<OrphanResult>();
        OrphansList.ItemsSource = found;
        var progress = new Progress<string>(s => OrphanStatus.Text = s);
        var onFound = new Action<OrphanResult>(r => Dispatcher.BeginInvoke(() => found.Add(r)));
        try
        {
            var portable = _portable.ToList();
            var results = await OrphanFinder.FindAsync(_installed, portable, progress, onFound, token);
            OrphansList.ItemsSource = results;
            NavOrphansCount.Text = results.Count > 0 ? results.Count.ToString() : "";
            OrphanSubtitle.Text = results.Count == 0
                ? L.T("Nenhuma sobra encontrada. Seu sistema está limpo!")
                : L.F($"{results.Count} programa(s) já removido(s) deixaram sobras — {Format.Bytes(results.Sum(r => r.TotalSize))} no total. Nada vem marcado: revise cada um.");
            OrphansEmpty.Text = L.T("Nenhuma sobra encontrada.");
            OrphansEmpty.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            OrphanSubtitle.Text = L.T("Busca cancelada.");
            OrphansEmpty.Text = L.T("Busca cancelada.");
            OrphansEmpty.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            App.LogCrash(ex);
            OrphanSubtitle.Text = L.T("Erro na busca: ") + ex.Message;
        }
        finally
        {
            OrphanBusyPanel.Visibility = Visibility.Collapsed;
            OrphanScanText.Text = L.T("Procurar de novo");
            _orphanCts?.Dispose();
            _orphanCts = null;
        }
    }

    private void OrphansList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement((ItemsControl)sender, d) is ListBoxItem { DataContext: OrphanResult r })
            OpenOrphan(r);
    }

    private void OrphanReview_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is OrphanResult r) OpenOrphan(r);
    }

    private void OpenOrphan(OrphanResult r)
    {
        var others = _installed.Where(a => !OrphanFinder.IsBrokenEntry(a)).Concat(_portable).ToList();
        var w = new UninstallWindow(new AppItem(r.Ghost), others) { Owner = this };
        w.ShowDialog();
        LoadSessions();
    }

    private void BuildChips()
    {
        if (SourceChips is null) return;
        SourceChips.Children.Clear();
        var pool = _items.Where(i => !IsGamesPage || i.IsGame).ToList();
        bool first = true;
        foreach (var (label, pred) in SourceFilters)
        {
            if (IsGamesPage && label == L.T("Programas")) continue;
            var n = pool.Count(i => pred(i.App));
            if (!first && n == 0) continue;
            var rb = new RadioButton
            {
                Style = (Style)FindResource("Chip"), Margin = new Thickness(0, 0, 8, 6), GroupName = "src", Content = $"{label}  {n}", IsChecked = first,
            };
            var p = pred;
            rb.Checked += (_, _) => { _sourceFilter = p; Refilter(); };
            SourceChips.Children.Add(rb);
            first = false;
        }
        _sourceFilter = _ => true;
    }

    private bool Matches(AppItem i, bool games)
    {
        if (games && !i.IsGame) return false;
        var q = SearchBox.Text.Trim();
        if (q.Length > 0 && !(i.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || (i.App.Publisher ?? "").Contains(q, StringComparison.CurrentCultureIgnoreCase)))
            return false;
        return _sourceFilter(i.App);
    }

    private void Refilter()
    {
        var view = IsGamesPage ? _gamesView : _appsView;
        if (view is null) return;
        view.Refresh();
        var shown = view.Cast<AppItem>().ToList();
        var total = shown.Sum(i => i.Size);
        PageSubtitle.Text = L.F($"{shown.Count} {(IsGamesPage ? L.T("jogos") : L.T("itens"))} instalados  •  {Format.Bytes(total)} em disco");
        EmptyText.Visibility = shown.Count == 0 && LoadingPanel.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplySort()
    {
        foreach (var v in new[] { _appsView, _gamesView })
        {
            if (v is null) continue;
            v.SortDescriptions.Clear();
            if (SortSize.IsChecked == true) v.SortDescriptions.Add(new SortDescription(nameof(AppItem.Size), ListSortDirection.Descending));
            v.SortDescriptions.Add(new SortDescription(nameof(AppItem.Name), ListSortDirection.Ascending));
        }
    }

    private void Sort_Checked(object sender, RoutedEventArgs e) { ApplySort(); Refilter(); }
    private void Filter_Changed(object sender, EventArgs e) => Refilter();
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAppsAsync();

    private void DryRun_Changed(object sender, RoutedEventArgs e)
    {
        App.Settings.DryRun = DryRunBox.IsChecked == true;
        App.Settings.Save();
        UpdateDryRunHint();
    }

    private void UpdateDryRunHint() => DryRunHint.Text = DryRunBox.IsChecked == true
        ? L.T("Ligado: só mostra o que seria removido. Nada é apagado.")
        : L.T("Desligado: a remoção é real (vai para a quarentena).");

    private async void RowRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is AppItem item) await OpenUninstall(item);
    }

    private async void AppsList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement((ItemsControl)sender, d) is ListBoxItem { DataContext: AppItem item })
            await OpenUninstall(item);
    }

    private async Task OpenUninstall(AppItem item)
    {
        var w = new UninstallWindow(item, _items.Select(i => i.App).ToList()) { Owner = this };
        w.ShowDialog();
        LoadSessions();
        if (w.Changed) await LoadAppsAsync();
    }

    // ---------------- Vários de uma vez ----------------

    private AppItem NewItem(InstalledApp a) => new(a) { CheckedChanged = UpdateBatchBar };

    private void UpdateBatchBar()
    {
        var marked = _items.Where(i => i.IsChecked).ToList();
        BatchBar.Visibility = marked.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (marked.Count == 0) return;
        var names = string.Join(", ", marked.Take(4).Select(i => i.Name)) + (marked.Count > 4 ? L.F($" e mais {marked.Count - 4}") : "");
        BatchText.Text = L.F($"{marked.Count} marcado(s) • {Format.Bytes(marked.Sum(i => i.Size))}   —   {names}");
        BatchText.ToolTip = string.Join("\n", marked.Select(i => i.Name));
    }

    private void BatchClear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in _items.Where(i => i.IsChecked).ToList()) i.IsChecked = false;
    }

    private async void Batch_Click(object sender, RoutedEventArgs e)
    {
        var marked = _items.Where(i => i.IsChecked).ToList();
        if (marked.Count == 1) { await OpenUninstall(marked[0]); return; }   // um só: a tela completa tem mais opções
        if (marked.Count == 0) return;
        var w = new BatchWindow(marked, _items.Select(i => i.App).ToList()) { Owner = this };
        w.ShowDialog();
        LoadSessions();
        if (w.Changed) await LoadAppsAsync();
    }

    // ---------------- Escanear pastas ----------------

    private readonly System.Collections.ObjectModel.ObservableCollection<FolderRow> _folderRows = new();
    private ICollectionView? _folderView;
    private string _folderFilter = "all";
    private CancellationTokenSource? _folderCts;
    private readonly List<string> _customRoots = new();
    private bool _syncingFolderSelect;

    private void EnsureFolderView()
    {
        if (_folderView != null) return;
        _folderView = CollectionViewSource.GetDefaultView(_folderRows);
        _folderView.Filter = o => _folderFilter == "all" || (_folderFilter == "high" ? ((FolderRow)o).IsHigh : ((FolderRow)o).Group == _folderFilter);
        FolderList.ItemsSource = _folderView;
    }

    private void OrphanTab_Checked(object sender, RoutedEventArgs e)
    {
        if (OrphanGhostsView is null || FolderScanView is null) return;
        var folders = OrphanTabFolders.IsChecked == true;
        OrphanGhostsView.Visibility = folders ? Visibility.Collapsed : Visibility.Visible;
        FolderScanView.Visibility = folders ? Visibility.Visible : Visibility.Collapsed;
        if (folders) EnsureFolderView();
    }

    private void ExtraRoot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("Escolha uma pasta para escanear (escolher uma já adicionada remove ela)") };
        if (dlg.ShowDialog(this) != true) return;
        var existing = _customRoots.FirstOrDefault(f => f.Equals(dlg.FolderName, StringComparison.OrdinalIgnoreCase));
        if (existing != null) _customRoots.Remove(existing); else _customRoots.Add(dlg.FolderName);
        CustomRootsText.Text = _customRoots.Count == 0 ? "" : "+ " + string.Join(", ", _customRoots);
    }

    private async void FolderScan_Click(object sender, RoutedEventArgs e)
    {
        if (_folderCts != null) { _folderCts.Cancel(); return; }   // segundo clique = cancelar
        var def = FolderAudit.DefaultRoots();
        var roots = new List<FolderAudit.Root>();
        if (RootRoaming.IsChecked == true) roots.Add(def[0]);
        if (RootLocal.IsChecked == true) roots.Add(def[1]);
        if (RootLocalLow.IsChecked == true) roots.Add(def[2]);
        if (RootProgramData.IsChecked == true) roots.Add(def[3]);
        if (RootDocuments.IsChecked == true) roots.Add(def[4]);
        if (RootUser.IsChecked == true) roots.Add(def[5]);
        roots.AddRange(_customRoots.Select(FolderAudit.CustomRoot));
        if (roots.Count == 0) { Dialog.Info(this, L.T("Nenhuma pasta escolhida"), L.T("Marque pelo menos uma pasta para escanear."), DialogKind.Warning); return; }

        EnsureFolderView();
        _folderCts = new CancellationTokenSource();
        var token = _folderCts.Token;
        FolderScanText.Text = L.T("Cancelar escaneamento");
        FolderBusyPanel.Visibility = Visibility.Visible;
        FolderToolbar.Visibility = Visibility.Collapsed;
        FolderEmpty.Visibility = Visibility.Collapsed;
        _folderRows.Clear();
        var progress = new Progress<string>(s => FolderStatus.Text = s);
        try
        {
            var entries = await FolderAudit.ScanAsync(roots, _installed, _portable.ToList(), progress, null, token);
            foreach (var en in entries)
            {
                var row = new FolderRow(en);
                row.PropertyChanged += (_, ev) => { if (ev.PropertyName == nameof(FolderRow.IsChecked)) UpdateFolderSummary(); };
                _folderRows.Add(row);
            }
            var high = entries.Where(x => x.Usage?.Certainty == UselessCertainty.High).ToList();
            var inUse = entries.Count(x => x.Usage?.Certainty == UselessCertainty.InUse);
            var unassoc = entries.Where(x => x.Assoc is FolderAssoc.Unknown or FolderAssoc.Removed).ToList();
            FolderSubtitle.Text = entries.Count == 0
                ? L.T("Nada encontrado nos locais escolhidos.")
                : L.F($"{entries.Count} itens (pastas e arquivos) analisados  •  {high.Count} com certeza alta de serem inúteis ({Format.Bytes(high.Sum(x => x.SizeBytes))})  •  ") +
                  L.F($"{unassoc.Count} sem programa associado  •  {inUse} em uso agora. Só as de certeza alta são marcadas pelo botão; confira o resto uma a uma.");
            FolderToolbar.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FolderEmpty.Text = L.T("Nada encontrado.");
            FolderEmpty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _folderView?.Refresh();
            UpdateFolderSummary();
        }
        catch (OperationCanceledException)
        {
            FolderSubtitle.Text = L.T("Escaneamento cancelado.");
            FolderEmpty.Text = L.T("Escaneamento cancelado.");
            FolderEmpty.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            App.LogCrash(ex);
            FolderSubtitle.Text = L.T("Erro ao escanear: ") + ex.Message;
        }
        finally
        {
            FolderBusyPanel.Visibility = Visibility.Collapsed;
            FolderScanText.Text = L.T("Escanear de novo");
            _folderCts?.Dispose();
            _folderCts = null;
        }
    }

    /// <summary>Abre o Explorador no item: arquivo → com ele selecionado; pasta → abre a própria pasta para você olhar o conteúdo.</summary>
    private void FolderOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not FolderRow row) return;
        var path = row.FullPath;
        try
        {
            if (System.IO.File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (System.IO.Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else
                Dialog.Info(this, L.T("Já não existe"), L.F($"{path}\n\nEste item não está mais no disco (talvez já tenha sido removido)."), DialogKind.Warning);
        }
        catch (Exception ex) { Dialog.Info(this, L.T("Não foi possível abrir"), ex.Message, DialogKind.Warning); }
    }

    private void FolderFilter_Checked(object sender, RoutedEventArgs e)
    {
        _folderFilter = (sender as FrameworkElement)?.Tag as string ?? "all";
        _folderView?.Refresh();
        UpdateFolderSummary();
    }

    private IEnumerable<FolderRow> VisibleFolderRows => _folderView?.Cast<FolderRow>() ?? Enumerable.Empty<FolderRow>();

    private void FolderSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingFolderSelect) return;
        var on = FolderSelectAll.IsChecked == true;
        foreach (var r in VisibleFolderRows.ToList()) r.IsChecked = on && r.CanCheck && r.IsBulkSelectable;
    }

    private void UpdateFolderSummary()
    {
        var marked = _folderRows.Where(r => r.IsChecked).ToList();
        FolderSelCount.Text = marked.Count == 0 ? L.T("Nenhuma marcada") : L.F($"{marked.Count} marcada(s) • {Format.Bytes(marked.Sum(r => r.Size))}");
        FolderReviewBtn.IsEnabled = marked.Count > 0;
        var bulk = VisibleFolderRows.Where(r => r.CanCheck && r.IsBulkSelectable).ToList();
        _syncingFolderSelect = true;
        FolderSelectAll.IsChecked = bulk.Count > 0 && bulk.All(r => r.IsChecked);
        _syncingFolderSelect = false;
    }

    private async void FolderReview_Click(object sender, RoutedEventArgs e)
    {
        var marked = _folderRows.Where(r => r.IsChecked).ToList();
        if (marked.Count == 0) { Dialog.Info(this, L.T("Nada marcado"), L.T("Marque as pastas que quer revisar.")); return; }

        // Última checagem, agora: o que estava livre no escaneamento pode ter sido aberto depois.
        FolderReviewBtn.IsEnabled = false;
        List<(FolderRow row, List<string> why)> inUse;
        try
        {
            inUse = await Task.Run(() =>
            {
                var running = UsageAnalyzer.RunningImagesNow();
                return marked.Select(r => (row: r, why: UsageAnalyzer.InUseRightNow(r.FullPath, running))).Where(x => x.why.Count > 0).ToList();
            });
        }
        finally { FolderReviewBtn.IsEnabled = true; }
        if (inUse.Count > 0)
        {
            foreach (var (row, _) in inUse) row.IsChecked = false;
            Dialog.Info(this, L.T("Algumas pastas estão em uso agora"),
                L.T("Desmarquei as pastas abaixo porque algo as está usando neste momento:") + Environment.NewLine + Environment.NewLine +
                string.Join(Environment.NewLine, inUse.SelectMany(x => x.why).Take(10)) + Environment.NewLine + Environment.NewLine +
                L.T("Feche o programa que as usa e escaneie de novo, ou marque outras pastas."), DialogKind.Warning);
            marked = marked.Where(r => r.IsChecked).ToList();
            if (marked.Count == 0) return;
        }

        var findings = marked.Select(r =>
        {
            var f = r.E.Finding;
            // Você já marcou a pasta aqui: ela vem marcada na revisão — exceto as de risco (programa instalado/em uso), que exigem desbloqueio.
            f.SuggestedSelected = !f.IsBlocked && f.Risk != RiskLevel.Dangerous;
            return f;
        }).ToList();
        var synthetic = new InstalledApp { Id = "folders:" + Guid.NewGuid().ToString("N"), Name = L.T("Pastas selecionadas"), Source = AppSource.Removido };
        var others = _installed.Where(a => !OrphanFinder.IsBrokenEntry(a)).Concat(_portable).ToList();
        var w = new UninstallWindow(new AppItem(synthetic), others, findings) { Owner = this };
        w.ShowDialog();
        LoadSessions();
        if (w.Changed)
        {
            foreach (var gone in _folderRows.Where(r => !System.IO.Directory.Exists(r.FullPath) && !System.IO.File.Exists(r.FullPath)).ToList()) _folderRows.Remove(gone);
            UpdateFolderSummary();
        }
    }

    // ---------------- Quarentena ----------------

    private bool _syncingQSelect;

    private void LoadSessions()
    {
        var sessions = QuarantineManager.ListSessions();
        var rows = sessions.Select(s => new QuarantineRow(s)).ToList();
        foreach (var r in rows)
            r.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(QuarantineRow.IsChecked)) UpdateQSelection(); };
        SessionsList.ItemsSource = rows;
        ShowSessionItems();
        var total = sessions.Sum(s => s.TotalSize);
        QuarantineSubtitle.Text = sessions.Count == 0
            ? L.T("Tudo o que você remover passa por aqui antes — dá para desfazer.")
            : L.F($"{sessions.Count} remoção(ões) guardadas  •  {Format.Bytes(total)} ocupando espaço até serem excluídas");
        NavQuarantineCount.Text = sessions.Count > 0 ? sessions.Count.ToString() : "";
        QuarantineEmpty.Visibility = sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SessionDetail.Visibility = sessions.Count == 0 ? Visibility.Hidden : Visibility.Visible;
        QSelectBar.Visibility = sessions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        QRestoreBtn.IsEnabled = QPurgeBtn.IsEnabled = QReportBtn.IsEnabled = sessions.Count > 0;
        if (sessions.Count > 0) SessionsList.SelectedIndex = 0;
        UpdateQSelection();
    }

    private List<QuarantineRow> QRows => (SessionsList.ItemsSource as IEnumerable<QuarantineRow>)?.ToList() ?? new();

    private void UpdateQSelection()
    {
        var rows = QRows;
        var n = rows.Count(r => r.IsChecked);
        _syncingQSelect = true;
        QSelectAll.IsChecked = rows.Count > 0 && n == rows.Count;
        _syncingQSelect = false;
        QSelectCount.Text = n == 0 ? L.T("Nenhuma marcada") : n == 1 ? L.T("1 marcada") : L.F($"{n} marcadas");
    }

    private void QSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingQSelect) return;
        var on = QSelectAll.IsChecked == true;
        foreach (var r in QRows) r.IsChecked = on;
    }

    private void SessionsList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSessionItems();

    private void ShowSessionItems()
    {
        SessionItemsList.ItemsSource = (SessionsList.SelectedItem as QuarantineRow)?.S.Items.Select(i => new QuarantineItemRow(i) { Changed = UpdateItemSelection }).ToList();
        UpdateItemSelection();
    }

    private List<QuarantineItem> MarkedItems => (SessionItemsList.ItemsSource as IEnumerable<QuarantineItemRow>)?.Where(r => r.IsChecked && r.CanCheck).Select(r => r.I).ToList() ?? new();

    private void UpdateItemSelection()
    {
        var n = MarkedItems.Count;
        QRestoreItemsBtn.IsEnabled = n > 0;
        QRestoreItemsText.Text = n == 0 ? L.T("Restaurar itens marcados") : n == 1 ? L.T("Restaurar 1 item") : L.F($"Restaurar {n} itens");
    }

    /// <summary>Sessões alvo da ação: as marcadas; se nenhuma estiver marcada, a que está selecionada na lista.</summary>
    private List<QuarantineSession> TargetSessions()
    {
        var marked = QRows.Where(r => r.IsChecked).Select(r => r.S).ToList();
        if (marked.Count > 0) return marked;
        if (SessionsList.SelectedItem is QuarantineRow row) return new List<QuarantineSession> { row.S };
        Dialog.Info(this, L.T("Nada selecionado"), L.T("Marque uma ou mais remoções na lista (ou use “Selecionar tudo”)."));
        return new();
    }

    private void QOpen_Click(object sender, RoutedEventArgs e)
    {
        var folder = (SessionsList.SelectedItem as QuarantineRow)?.S.Folder ?? QuarantineManager.Root;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    private void QHistory_Click(object sender, RoutedEventArgs e)
    {
        var file = QuarantineManager.HistoryFile;
        if (!System.IO.File.Exists(file)) { Dialog.Info(this, L.T("Histórico vazio"), L.T("Nada foi removido ou restaurado ainda.")); return; }
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
    }

    private void QLogs_Click(object sender, RoutedEventArgs e)
    {
        var dir = KnownDirs.Ensure(DeepUninstaller.Core.Util.Log.Folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private async void QRestore_Click(object sender, RoutedEventArgs e)
    {
        var targets = TargetSessions();
        if (targets.Count == 0) return;
        var items = targets.Sum(s => s.DoneCount);
        var what = targets.Count == 1 ? $"“{targets[0].AppName}”" : L.F($"{targets.Count} remoções");
        if (!Dialog.Confirm(this, L.T("Restaurar?"), L.F($"Os {items} item(ns) de {what} voltarão para os locais originais (arquivos, pastas e registro)."), L.T("Restaurar"))) return;
        await RestoreAsync(targets, null, targets.Count == 1 ? L.F($"“{targets[0].AppName}” voltou ao que era antes.") : L.F($"{targets.Count} remoções voltaram ao que eram antes."));
    }

    private async void QRestoreItems_Click(object sender, RoutedEventArgs e)
    {
        var items = MarkedItems;
        if (items.Count == 0 || SessionsList.SelectedItem is not QuarantineRow row) return;
        if (!Dialog.Confirm(this, L.T("Restaurar só estes itens?"),
                string.Join("\n", items.Take(8).Select(i => "• " + i.DisplayPath)) + (items.Count > 8 ? L.F($"\n… e mais {items.Count - 8}") : "") + L.T("\n\nO resto da remoção continua na quarentena."), L.T("Restaurar"))) return;
        await RestoreAsync(new() { row.S }, items, items.Count == 1 ? L.T("O item voltou ao lugar original.") : L.F($"{items.Count} itens voltaram ao lugar original."));
    }

    private async Task RestoreAsync(List<QuarantineSession> targets, List<QuarantineItem>? only, string success)
    {
        // O programa foi reinstalado ou recriou a pasta: em vez de só falhar, oferece juntar.
        var conflict = RestoreConflict.Stop;
        var clash = await Task.Run(() => targets.SelectMany(t => t.Items).Where(i => (only == null || only.Contains(i)) && QuarantineSession.Conflicts(i)).ToList());
        if (clash.Count > 0)
        {
            var merge = Dialog.ConfirmWithOption(this, L.T("Já existe no lugar original"),
                string.Join("\n", clash.Take(6).Select(i => "• " + i.OriginalPath)) + (clash.Count > 6 ? L.F($"\n… e mais {clash.Count - 6}") : "") +
                L.T("\n\nPosso juntar o que está na quarentena com o que existe hoje. Sem juntar, estes itens continuam na quarentena e o resto é restaurado."),
                L.T("Em arquivos repetidos, usar a versão da quarentena"), out var preferOld, L.T("Juntar"), L.T("Não juntar"), DialogKind.Warning);
            if (merge) conflict = preferOld ? RestoreConflict.MergePreferQuarantine : RestoreConflict.MergeKeepCurrent;
        }
        List<string> errors;
        var progress = new Progress<string>(s => QuarantineSubtitle.Text = s);
        IsEnabled = false;
        try { errors = await Task.Run(() => targets.SelectMany(t => QuarantineManager.Restore(t, progress, only, conflict)).ToList()); }
        catch (Exception ex) { App.LogCrash(ex); errors = new() { ex.Message }; }
        finally { IsEnabled = true; }
        LoadSessions();
        await LoadAppsAsync();
        if (errors.Count == 0) Dialog.Info(this, L.T("Restaurado"), success, DialogKind.Success);
        else Dialog.Info(this, L.T("Restaurado com observações"), string.Join("\n", errors.Take(15)), DialogKind.Warning);
    }

    private async void QPurge_Click(object sender, RoutedEventArgs e)
    {
        var targets = TargetSessions();
        if (targets.Count == 0) return;
        var size = Format.Bytes(targets.Sum(s => s.TotalSize));
        var what = targets.Count == 1 ? $"“{targets[0].AppName}”" : L.F($"{targets.Count} remoções");
        if (!Dialog.Confirm(this, L.T("Excluir definitivamente?"), L.F($"Os itens de {what} ({size}) serão apagados para sempre e o espaço será liberado.\n\nIsto não pode ser desfeito."),
                L.T("Excluir para sempre"), kind: DialogKind.Danger)) return;
        await PurgeAsync(targets);
    }

    /// <summary>Fora da thread da interface: uma sessão com um jogo inteiro leva minutos para apagar.</summary>
    private async Task PurgeAsync(List<QuarantineSession> targets)
    {
        var progress = new Progress<string>(s => QuarantineSubtitle.Text = s);
        int scheduled = 0;
        string? error = null;
        PageQuarantine.IsEnabled = false;
        try { scheduled = await Task.Run(() => targets.Sum(t => QuarantineManager.Purge(t, progress))); }
        catch (Exception ex) { App.LogCrash(ex); error = ex.Message; }
        finally { PageQuarantine.IsEnabled = true; }
        LoadSessions();
        if (error != null) Dialog.Info(this, L.T("Parte não foi excluída"), error, DialogKind.Warning);
        else Dialog.Info(this, L.T("Excluído"), scheduled > 0 ? L.F($"{scheduled} arquivo(s) em uso serão apagados na próxima reinicialização.") : L.T("Espaço liberado."), DialogKind.Success);
    }

    /// <summary>Remoções com o prazo vencido: nunca some nada sem perguntar.</summary>
    private async Task AskExpiredAsync()
    {
        try
        {
            var expired = await Task.Run(() => QuarantineManager.Expired(App.Settings.AutoPurgeDays, App.Settings.AutoPurgeSavesDays));
            if (expired.Count == 0) return;
            var lines = expired.Take(8).Select(s => $"• {s.AppName} — {s.CreatedLabel}, {s.SizeLabel}" + (s.HasSaves ? L.T("  (tem SAVES de jogo)") : ""));
            var msg = L.F($"O prazo destas remoções na quarentena acabou ({Format.Bytes(expired.Sum(s => s.TotalSize))}):\n\n") + string.Join("\n", lines) +
                      (expired.Count > 8 ? L.F($"\n… e mais {expired.Count - 8}") : "") + L.T("\n\nExcluir agora libera o espaço, mas não dá mais para restaurar.");
            if (Dialog.Confirm(this, L.T("Excluir remoções antigas?"), msg, L.T("Excluir para sempre"), L.T("Guardar por mais 30 dias"), DialogKind.Danger)) await PurgeAsync(expired);
            else { foreach (var s in expired) QuarantineManager.KeepLonger(s, 30); LoadSessions(); }
        }
        catch (Exception ex) { Log.Warn("Aviso de prazo da quarentena falhou", ex); }
    }

    private void PurgeDaysSave_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PurgeDaysBox.Text, out var d) || d is < 0 or > 36500 || !int.TryParse(PurgeSavesBox.Text, out var saves) || saves is < 0 or > 36500)
        { Dialog.Info(this, L.T("Valor inválido"), L.T("Digite um número de dias (0 = nunca excluir)."), DialogKind.Warning); return; }
        if (saves > 0 && d > 0 && saves < d) { saves = d; PurgeSavesBox.Text = d.ToString(); }   // saves nunca vencem antes do resto
        App.Settings.AutoPurgeDays = d;
        App.Settings.AutoPurgeSavesDays = saves;
        App.Settings.Save();
        LoadSessions();
        Dialog.Info(this, "Salvo", d == 0 ? L.T("O programa nunca vai sugerir excluir o que está na quarentena.")
            : L.F($"Remoções com mais de {d} dias serão oferecidas para exclusão ao abrir o programa. ") +
              (saves == 0 ? L.T("As que têm saves de jogos nunca vencem.") : L.F($"As que têm saves de jogos, só depois de {saves} dias.")) + L.T(" Nada é apagado sem perguntar."), DialogKind.Success);
    }

    private void QReport_Click(object sender, RoutedEventArgs e)
    {
        var targets = TargetSessions();
        if (targets.Count > 0) ReportExport.Save(this, targets);
    }

    // ---------------- Monitor ----------------

    private void LoadTraces()
    {
        var traces = InstallMonitor.ListTraces();
        TracesList.ItemsSource = traces;
        TraceItemsList.ItemsSource = null;
        TracesEmpty.Visibility = traces.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateTraceSelection();
    }

    private void UpdateTraceSelection()
    {
        var t = TracesList.SelectedItem as InstallTrace;
        TraceDeleteBtn.IsEnabled = t != null;
        TraceItemsEmpty.Visibility = t == null ? Visibility.Visible : Visibility.Collapsed;
        if (t != null && t.Items.Count == 0) { TraceItemsEmpty.Text = L.T("Este rastro está vazio"); TraceItemsEmpty.Hint = L.T("A instalação não criou nada que pudesse ser detectado."); TraceItemsEmpty.Visibility = Visibility.Visible; }
        else { TraceItemsEmpty.Text = L.T("Selecione um rastro"); TraceItemsEmpty.Hint = L.T("Aqui aparece tudo o que o programa criou durante a instalação."); }
    }

    private readonly InstallWatcher _watcher;
    private bool _loadingAutoMon;

    private void UpdateAutoMonHint() => AutoMonHint.Text = App.Settings.AutoMonitor
        ? L.T("Ligado: com o DeepUninstaller aberto, ao rodar um instalador ele tira a foto sozinho e salva o rastro quando a instalação termina. Mantenha-o aberto (pode minimizar).")
        : L.T("Desligado: use o modo manual abaixo para registrar uma instalação.");

    private void AutoMon_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingAutoMon) return;
        App.Settings.AutoMonitor = AutoMonBox.IsChecked == true;
        App.Settings.Save();
        UpdateAutoMonHint();
    }

    private void RefreshMonitorState()
    {
        var pending = InstallMonitor.HasPending;
        var auto = _watcher.IsCapturing;
        MonStartBtn.IsEnabled = !pending && !auto;
        MonFinishBtn.IsEnabled = pending || auto;
        MonCancelBtn.IsEnabled = pending || auto;
        TraceNameBox.IsEnabled = !pending && !auto;
        MonitorDot.Visibility = pending || auto ? Visibility.Visible : Visibility.Collapsed;
        if (auto) MonStatus.Text = L.F($"Instalação detectada (“{_watcher.CurrentLabel}”). Acompanhando sozinho; conclui quando o instalador fechar.");
        else if (pending) MonStatus.Text = L.F($"Monitorando “{InstallMonitor.PendingName}”. Instale o programa e depois clique em “Já instalei — concluir”.");
    }

    private async void MonStart_Click(object sender, RoutedEventArgs e)
    {
        var name = TraceNameBox.Text.Trim();
        if (name.Length == 0) { Dialog.Info(this, L.T("Falta o nome"), L.T("Digite o nome do programa que você vai instalar."), DialogKind.Warning); return; }
        await RunMonitor(() => InstallMonitor.StartAsync(name, new Progress<string>(s => MonStatus.Text = s)));
        RefreshMonitorState();
    }

    private async void MonFinish_Click(object sender, RoutedEventArgs e)
    {
        if (_watcher.IsCapturing)
        {
            MonBusy.Visibility = Visibility.Visible;
            MonFinishBtn.IsEnabled = MonCancelBtn.IsEnabled = false;
            try { await _watcher.FinishNowAsync(new Progress<string>(s => MonStatus.Text = s)); }
            finally { MonBusy.Visibility = Visibility.Collapsed; }
            return;
        }
        InstallTrace? t = null;
        await RunMonitor(async () => t = await InstallMonitor.FinishAsync(new Progress<string>(s => MonStatus.Text = s)));
        RefreshMonitorState();
        LoadTraces();
        if (t != null) MonStatus.Text = L.F($"Rastro “{t.Name}” salvo com {t.Items.Count} item(ns). Ele será usado sozinho quando você remover esse programa.");
    }

    private async void MonCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_watcher.IsCapturing) { await _watcher.CancelAsync(); return; }
        InstallMonitor.CancelPending();
        MonStatus.Text = L.T("Monitoramento cancelado.");
        RefreshMonitorState();
    }

    private async Task RunMonitor(Func<Task> work)
    {
        MonBusy.Visibility = Visibility.Visible;
        MonStartBtn.IsEnabled = MonFinishBtn.IsEnabled = MonCancelBtn.IsEnabled = false;
        try { await work(); }
        catch (Exception ex) { MonStatus.Text = L.T("Erro: ") + ex.Message; }
        finally { MonBusy.Visibility = Visibility.Collapsed; }
    }

    private void TracesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        TraceItemsList.ItemsSource = (TracesList.SelectedItem as InstallTrace)?.Items;
        UpdateTraceSelection();
    }

    private void TraceDelete_Click(object sender, RoutedEventArgs e)
    {
        if (TracesList.SelectedItem is not InstallTrace t) { Dialog.Info(this, L.T("Nenhum rastro selecionado"), L.T("Escolha um rastro na lista.")); return; }
        if (!Dialog.Confirm(this, L.T("Excluir rastro?"), L.F($"O rastro “{t.Name}” será apagado. O programa em si não é afetado."), L.T("Excluir"), kind: DialogKind.Warning)) return;
        InstallMonitor.Delete(t);
        LoadTraces();
    }
}
