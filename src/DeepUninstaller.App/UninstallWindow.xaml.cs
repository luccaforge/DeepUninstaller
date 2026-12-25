using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Monitor;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.App;

public partial class UninstallWindow : Window
{
    private sealed record TraceOption(string Label, InstallTrace? Trace);

    private readonly InstalledApp _app;
    private readonly IReadOnlyList<InstalledApp> _all;
    private readonly bool _dryRun;
    private Evidence? _ev;
    private readonly ObservableCollection<FindingItem> _items = new();
    private ListCollectionView? _view;
    private string _riskFilter = "all";
    private TaskCompletionSource<bool>? _waitTcs;
    private QuarantineSession? _session;
    private bool _busy;
    private readonly OnlineEnricher _enricher = new();
    private readonly CancellationTokenSource _closeCts = new();

    /// <summary>True se algo foi realmente alterado (para recarregar a lista).</summary>
    public bool Changed { get; private set; }

    private static readonly string[] StepNames = { L.T("Opções"), L.T("Desinstalar e analisar"), L.T("Revisar"), L.T("Concluído") };
    private readonly List<(Border circle, TextBlock num, TextBlock label, Rectangle? line)> _steps = new();

    /// <summary>Achados já prontos (do "Escanear pastas"): pula a varredura e vai direto para a revisão.</summary>
    private readonly List<Finding>? _preset;

    public UninstallWindow(AppItem item, IReadOnlyList<InstalledApp> all, List<Finding>? preset = null)
    {
        InitializeComponent();
        _preset = preset;
        _app = item.App;
        _all = all;
        _dryRun = App.Settings.DryRun;
        _progress = new Progress<string>(Log);

        // Cabeçalho
        AppTitle.Text = _app.Name;
        HeroInitial.Text = item.Initial;
        if (item.Cover != null) HeroImage.Source = item.Cover;
        if (item.Icon != null) { HeroIcon.Source = item.Icon; HeroIconBox.Visibility = Visibility.Visible; }
        AddPill(_app.SourceLabel, item.SourceBrush);
        foreach (var t in new[] { _app.Publisher, _app.Version is { Length: > 0 } v ? "v" + v : null, _app.SizeLabel })
            if (!string.IsNullOrWhiteSpace(t)) AddPill(t!, new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)));
        DryRunBadge.Visibility = _dryRun ? Visibility.Visible : Visibility.Collapsed;
        QuarantineBtnText.Text = _dryRun ? L.T("Simular remoção") : L.T("Mover para a quarentena");
        BuildStepper();
        SetStep(0);

        // Opções
        RunNativeText.Text = NativeUninstaller.Describe(_app);
        RunNativeBox.IsEnabled = NativeUninstaller.HasNativeUninstaller(_app);
        RunNativeBox.IsChecked = RunNativeBox.IsEnabled;
        SilentBox.IsEnabled = RunNativeBox.IsEnabled && _app.Source != AppSource.Steam && !_app.IsPackaged;   // app da Loja já sai sem perguntas
        SilentBox.IsChecked = App.Settings.SilentUninstall && SilentBox.IsEnabled;
        RestorePointBox.IsChecked = App.Settings.RestorePoint && App.IsAdmin;
        RestorePointBox.IsEnabled = App.IsAdmin;
        BackupFolderBox.Text = App.Settings.EffectiveBackupFolder;
        BackupProgramHint.Text = _app.SizeBytes is > 0 ? L.F($"Tamanho aproximado: {Format.Bytes(_app.SizeBytes.Value)} — pode demorar em jogos grandes") : "";

        var traces = InstallMonitor.ListTraces();
        var options = new List<TraceOption> { new(L.T("Nenhum"), null) };
        options.AddRange(traces.Select(t => new TraceOption(L.F($"{t.Name}   ({t.CreatedLabel} • {t.Count} itens)"), t)));
        TraceList.ItemsSource = options;
        var auto = InstallMonitor.FindFor(_app, traces);
        TraceList.SelectedItem = options.FirstOrDefault(o => o.Trace == auto) ?? options[0];

        Loaded += async (_, _) => await PrepareAsync();
        Closing += OnClosing;
    }

    private void AddPill(string text, Brush bg)
    {
        AppPills.Children.Add(new Border
        {
            Style = (Style)FindResource("Pill"), Background = bg, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 3, 10, 3),
            Child = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
        });
    }

    // ---------------- Etapas ----------------

    private void BuildStepper()
    {
        for (int i = 0; i < StepNames.Length; i++)
        {
            var num = new TextBlock { Text = (i + 1).ToString(), FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var circle = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Child = num };
            var label = new TextBlock { Text = StepNames[i], Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Children = { circle, label } };
            Grid.SetColumn(sp, i * 2);
            Stepper.Children.Add(sp);
            Rectangle? line = null;
            if (i < StepNames.Length - 1)
            {
                line = new Rectangle { Height = 2, Margin = new Thickness(14, 0, 14, 0), RadiusX = 1, RadiusY = 1, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(line, i * 2 + 1);
                Stepper.Children.Add(line);
            }
            _steps.Add((circle, num, label, line));
        }
    }

    private void SetStep(int current)
    {
        var accent = (Brush)FindResource("AccentGradient");
        var muted = (Brush)FindResource("MutedBrush");
        var line = (Brush)FindResource("Line");
        for (int i = 0; i < _steps.Count; i++)
        {
            var (circle, num, label, ln) = _steps[i];
            bool done = i < current, active = i == current;
            circle.Background = done ? (Brush)FindResource("SafeBrush") : active ? accent : (Brush)FindResource("Surface");
            circle.BorderBrush = line; circle.BorderThickness = new Thickness(done || active ? 0 : 1);
            num.Text = done ? "" : (i + 1).ToString();
            num.FontFamily = done ? (FontFamily)FindResource("Icons") : new FontFamily("Segoe UI");
            num.Foreground = done || active ? Brushes.White : muted;
            label.Foreground = active ? (Brush)FindResource("Text") : muted;
            if (ln != null) ln.Fill = done ? (Brush)FindResource("SafeBrush") : line;
        }
    }

    private void ShowStep(FrameworkElement step)
    {
        ErrorPanel.Visibility = Visibility.Collapsed;
        ProgressBusy.Visibility = Visibility.Visible;
        foreach (var s in new FrameworkElement[] { StepOptions, StepProgress, StepReview, StepResult })
            s.Visibility = s == step ? Visibility.Visible : Visibility.Collapsed;
        SetStep(step == StepOptions ? 0 : step == StepProgress ? 1 : step == StepReview ? 2 : 3);
    }

    // ---------------- Passo 1 ----------------

    private async Task PrepareAsync()
    {
        EvidenceText.Text = L.T("Analisando o programa…");
        _ev = await Task.Run(() => EvidenceBuilder.Build(_app, _all));
        if (_preset != null)
        {
            var w = new List<string> { L.T("Estas são as pastas que você marcou no escaneamento. Na próxima tela você confere cada uma; itens de risco continuam bloqueados até você desbloquear.") };
            if (!App.IsAdmin) w.Insert(0, L.T("Sem permissão de administrador: parte das pastas pode não ser removida."));
            WarningsList.ItemsSource = w;
            EvidenceText.Text = L.F($"Pastas escolhidas:  {_preset.Count}{Environment.NewLine}")
                + string.Join(Environment.NewLine, _preset.Take(8).Select(f => "• " + f.Path))
                + (_preset.Count > 8 ? L.F($"{Environment.NewLine}… e mais {_preset.Count - 8}") : "");
            EvidenceBusy.Visibility = Visibility.Collapsed;
            StartBtn.IsEnabled = true;
            return;
        }
        var warnings = new List<string>(_ev.Warnings);
        var launcher = NativeUninstaller.LauncherRunningWarning(_app);
        if (launcher != null) warnings.Insert(0, launcher);
        var suspicious = NativeUninstaller.SuspiciousUninstallerWarning(_app);
        if (suspicious != null) warnings.Insert(0, suspicious);
        if (!App.IsAdmin) warnings.Insert(0, L.T("Sem permissão de administrador: parte das sobras não poderá ser removida."));
        if (_app.IsGhost) warnings.Insert(0, L.T("Este programa já foi removido. Estas são só as SOBRAS que ele deixou — nada vem marcado, revise com calma. Pastas de dados podem ter saves ou configurações."));
        if (_app.IsPortable) warnings.Insert(0, L.T("Programa solto (sem instalação): a pasta/arquivo dele será movida para a quarentena junto com as sobras. Dá para restaurar depois."));
        WarningsList.ItemsSource = warnings;
        RenderEvidence(null);

        // Internet: só o nome do programa é enviado. Falhou ou demorou? Segue só com o que há no PC.
        if (App.Settings.OnlineEnabled && !_app.IsGhost)
        {
            var baseText = EvidenceText.Text + L.T("\n\nConsultando a internet (só o nome do programa é enviado)…");
            EvidenceText.Text = baseText;
            var evProgress = new Progress<string>(s => EvidenceText.Text = baseText + "\n" + s);
            try
            {
                var online = await _enricher.EnrichAsync(_app, _ev, evProgress, _closeCts.Token);
                RenderEvidence(online);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { App.LogCrash(ex); RenderEvidence(null); }
        }
        EvidenceBusy.Visibility = Visibility.Collapsed;
        StartBtn.IsEnabled = true;
    }

    private void RenderEvidence(List<string>? online)
    {
        if (_ev is null) return;
        var lines = new List<string>
        {
            L.T("Pastas de instalação:  ") + (_ev.InstallDirs.Count > 0 ? string.Join("  |  ", _ev.InstallDirs) : _ev.ExtraFiles.Count > 0 ? string.Join("  |  ", _ev.ExtraFiles) : L.T("não informadas")),
            L.T("Nomes usados na busca:  ") + string.Join(", ", _ev.NameTokens.Concat(_ev.FolderTokens).Distinct()),
        };
        if (_ev.PublisherTokens.Count > 0) lines.Add(L.T("Fabricante:  ") + string.Join(", ", _ev.PublisherTokens));
        if (_ev.ExeFileNames.Count > 0) lines.Add(L.T("Executáveis:  ") + string.Join(", ", _ev.ExeFileNames.Take(10)) + (_ev.ExeFileNames.Count > 10 ? "…" : ""));
        if (_ev.HostDirs.Count > 0) lines.Add(L.T("Atrelado a:  ") + string.Join(", ", _ev.HostDirs.Select(h => h.Host)) + L.T(" (fica intacto)"));
        if (_app.Source == AppSource.Steam) lines.Add("Steam:  appid " + _app.StoreId + L.T(" — Workshop, shader cache, downloads e userdata deste jogo"));
        foreach (var p in _app.GhostProofs.Distinct().Take(3)) lines.Add(L.T("Prova:  ") + p);
        if (online != null)
        {
            if (online.Count > 0) foreach (var l in online) lines.Add("Internet:  " + l);
            else lines.Add(L.T("Internet:  nada novo para este programa"));
        }
        EvidenceText.Text = string.Join("\n", lines);
    }

    private void Log(string msg)
    {
        LogList.Items.Add($"{DateTime.Now:HH:mm:ss}   {msg}");
        LogList.ScrollIntoView(LogList.Items[^1]);
    }

    // Criado UMA vez, na thread da interface: um Progress criado dentro de Task.Run reportaria
    // de outra thread e derrubava o programa ao escrever no log.
    private IProgress<string> Progress => _progress ??= new Progress<string>(Log);
    private IProgress<string>? _progress;

    private string SafeName => string.Concat(_app.Name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();

    // ---------------- Passo 1 → 2 ----------------

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_ev is null) return;
        // Vazia = a padrão. Errada = avisa agora, e não no meio da remoção.
        var folder = BackupFolderBox.Text.Trim();
        if (folder.Length == 0) BackupFolderBox.Text = folder = AppSettings.DefaultBackupFolder;
        if (!AppSettings.IsValidFolder(folder))
        {
            Dialog.Info(this, L.T("Pasta de backup inválida"), L.F($"“{folder}” não é um caminho completo numa unidade que existe. Escolha outra pasta ou deixe em branco para usar a padrão."), DialogKind.Warning);
            BackupFolderBox.Focus();
            return;
        }
        _ev.Trace = (TraceList.SelectedItem as TraceOption)?.Trace;
        App.Settings.SilentUninstall = SilentBox.IsChecked == true;
        App.Settings.BackupFolder = folder.Equals(AppSettings.DefaultBackupFolder, StringComparison.OrdinalIgnoreCase) ? null : folder;
        App.Settings.Save();
        var ct = _closeCts.Token;

        _busy = true;
        ShowStep(StepProgress);
        try
        {
            if (RestorePointBox.IsChecked == true && _dryRun) Log(L.T("Simulação: o ponto de restauração não é criado."));
            else if (RestorePointBox.IsChecked == true)
            {
                ProgressTitle.Text = L.T("Criando o ponto de restauração…");
                Log(L.T("Criando um ponto de restauração do Windows (pode levar cerca de um minuto)…"));
                var why = await RestorePoint.CreateAsync("DeepUninstaller: " + _app.Name, ct);
                ct.ThrowIfCancellationRequested();
                Log(why is null ? L.T("Ponto de restauração criado.") : L.T("Ponto de restauração não criado: ") + why);
                if (why != null && !Dialog.Confirm(this, L.T("Ponto de restauração não criado"), why + L.T(".\n\nContinuar sem ele? A quarentena continua funcionando."), L.T("Continuar"), kind: DialogKind.Warning))
                { ShowStep(StepOptions); return; }
            }
            if (!_dryRun && _preset is null && !_app.IsGhost) await OpenPrograms.OfferToCloseAsync(this, _app, Log, ct);

            if (BackupProgramBox.IsChecked == true)
            {
                var dirs = _ev.InstallDirs.Where(Directory.Exists).ToList();
                if (dirs.Count == 0) Log(L.T("Backup do programa: nenhuma pasta de instalação encontrada."));
                else
                {
                    ProgressTitle.Text = L.T("Fazendo backup do programa…");
                    var zip = System.IO.Path.Combine(BackupFolderBox.Text.Trim(), $"{SafeName}_{DateTime.Now:yyyyMMdd-HHmm}_programa.zip");
                    var (files, skipped) = await ZipBackup.CreateAsync(zip, dirs, Progress, ct);
                    Log(L.F($"Backup salvo em {zip} ({files} arquivos{(skipped.Count > 0 ? L.F($", {skipped.Count} ignorados por estarem em uso") : "")})."));
                }
            }

            if (RunNativeBox.IsChecked == true)
            {
                if (_dryRun) Log(L.T("Simulação: o desinstalador oficial NÃO será executado."));
                else await RunNativeAsync();
            }

            ProgressTitle.Text = L.T("Procurando tudo o que sobrou…");
            ct.ThrowIfCancellationRequested();
            var findings = _preset ?? await ScanEngine.RunAsync(_ev, Progress, ct);
            Log(_preset != null ? L.F($"{findings.Count} pasta(s) para revisar.") : L.F($"Varredura concluída: {findings.Count} item(ns)."));
            ShowReview(findings);
        }
        catch (OperationCanceledException) when (_closeCts.IsCancellationRequested) { /* a janela foi fechada: para por aqui */ }
        catch (Exception ex) { ShowError(ex, StepOptions); }
        finally { _busy = false; }
    }

    /// <summary>Mostra o erro com um caminho de volta (antes a tela ficava presa aqui).</summary>
    private void ShowError(Exception ex, FrameworkElement back)
    {
        App.LogCrash(ex);
        Log(L.T("ERRO: ") + ex.Message);
        ProgressTitle.Text = L.T("Ocorreu um erro");
        _errorBack = back;
        ErrorBackBtn.Content = back == StepOptions ? L.T("Voltar às opções") : L.T("Voltar à revisão");
        ProgressBusy.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private FrameworkElement? _errorBack;
    private void ErrorBack_Click(object sender, RoutedEventArgs e) => ShowStep(_errorBack ?? StepOptions);

    private async Task RunNativeAsync()
    {
        Changed = true;
        if (_app.IsPackaged)
        {
            ProgressTitle.Text = L.T("Removendo o app pelo Windows…");
            Log(L.T("Pedindo ao Windows para remover o app…"));
            var error = await StoreInventory.RemoveAsync(_app, _closeCts.Token);
            Log(error is null ? L.T("O app foi removido pelo Windows.") : L.T("O Windows não removeu o app: ") + error);
            if (error != null && !Dialog.Confirm(this, L.T("O app não foi removido"), error + L.T("\n\nProcurar as sobras mesmo assim? Com o app instalado, o que for removido pode ser recriado."), L.T("Procurar mesmo assim"), kind: DialogKind.Warning))
                throw new InvalidOperationException(L.T("O Windows não removeu o app."));
            return;
        }
        if (_app.Source == AppSource.Steam && _app.StoreId != null)
        {
            ProgressTitle.Text = L.T("Desinstalando pela Steam…");
            Log(L.T("Pedindo à Steam para desinstalar (só o jogo — a Steam continua instalada). Confirme na janela da Steam."));
            NativeUninstaller.StartSteamUninstall(_app.StoreId);
            await WaitUntilUninstalled(L.T("Confirme a desinstalação na janela da Steam. Quando a Steam terminar, a busca começa sozinha. Se preferir não usar a Steam, clique em Continuar."));
            return;
        }

        var psi = NativeUninstaller.Build(_app, SilentBox.IsChecked == true);
        if (psi is null) { Log(L.T("Este programa não tem desinstalador oficial; seguindo para a busca.")); return; }
        ProgressTitle.Text = L.T("Executando o desinstalador oficial…");
        Log(L.F($"Executando: {psi.FileName} {psi.Arguments}"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closeCts.Token);   // fechar a janela também para de esperar
        ShowWait(L.T("Aguardando o desinstalador oficial terminar. Se ele travar ou você cancelar, clique em Continuar para procurar as sobras mesmo assim."), cts);
        try
        {
            if (NativeUninstaller.IsPerUser(_app))
                Log(L.T("Programa instalado só para o seu usuário: o desinstalador dele roda SEM privilégio de administrador (a limpeza das sobras continua completa)."));
            var code = await NativeUninstaller.RunAsync(_app, psi, cts.Token);
            Log(L.F($"O desinstalador terminou (código {code?.ToString() ?? "?"})."));
        }
        catch (OperationCanceledException) { _closeCts.Token.ThrowIfCancellationRequested(); Log(L.T("Espera pelo desinstalador interrompida.")); }
        catch (Exception ex) { Log(L.T("Não foi possível executar o desinstalador: ") + ex.Message); }
        finally { HideWait(); }

        if (NativeUninstaller.StillInstalled(_app))
            await WaitUntilUninstalled(L.T("O programa ainda aparece como instalado. Alguns desinstaladores continuam em segundo plano — termine-o. Se ele falhou ou foi cancelado, clique em Continuar para procurar as sobras mesmo assim."));
    }

    private void ShowWait(string message, CancellationTokenSource cts)
    {
        WaitText.Text = message;
        WaitPanel.Visibility = Visibility.Visible;
        _waitTcs = new TaskCompletionSource<bool>();
        _waitTcs.Task.ContinueWith(_ => { try { cts.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
    }

    private void HideWait()
    {
        WaitPanel.Visibility = Visibility.Collapsed;
        _waitTcs?.TrySetResult(false);
    }

    private async Task WaitUntilUninstalled(string message)
    {
        WaitText.Text = message;
        WaitPanel.Visibility = Visibility.Visible;
        _waitTcs = new TaskCompletionSource<bool>();
        while (NativeUninstaller.StillInstalled(_app) && !_waitTcs.Task.IsCompleted)
        {
            await Task.WhenAny(Task.Delay(1500, _closeCts.Token), _waitTcs.Task);
            _closeCts.Token.ThrowIfCancellationRequested();
        }
        Log(NativeUninstaller.StillInstalled(_app) ? L.T("Continuando sem confirmação de que o programa saiu.") : L.T("O programa foi desinstalado pelo método oficial."));
        HideWait();
    }

    private void WaitContinue_Click(object sender, RoutedEventArgs e) => _waitTcs?.TrySetResult(true);

    // ---------------- Passo 3: revisão ----------------

    private void ShowReview(List<Finding> findings)
    {
        _items.Clear();
        foreach (var f in findings)
        {
            var item = new FindingItem(f);
            item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FindingItem.IsChecked)) UpdateSummary(); };
            _items.Add(item);
        }
        _view = new ListCollectionView(_items) { Filter = o => PassesRiskFilter((FindingItem)o) };
        _view.SortDescriptions.Add(new SortDescription(nameof(FindingItem.Category), ListSortDirection.Ascending));
        _view.SortDescriptions.Add(new SortDescription(nameof(FindingItem.Risk), ListSortDirection.Ascending));
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FindingItem.CategoryLabel)));
        FindingsList.ItemsSource = _view;

        var hasUserData = findings.Any(f => f.Category is FindingCategory.Saves or FindingCategory.UserData);
        BackupSavesBox.Visibility = hasUserData ? Visibility.Visible : Visibility.Collapsed;
        BackupSavesBox.IsChecked = false;   // o backup .zip é opcional: começa desmarcado
        NothingFound.Visibility = findings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSummary();
        ShowStep(StepReview);
    }

    private bool PassesRiskFilter(FindingItem i) => _riskFilter switch
    {
        "safe" => i.F.Risk == RiskLevel.Safe,
        "caution" => i.F.Risk == RiskLevel.Caution,
        "danger" => i.F.Risk == RiskLevel.Dangerous,
        "sel" => i.IsChecked,
        _ => true
    };

    private void RiskFilter_Checked(object sender, RoutedEventArgs e)
    {
        _riskFilter = (sender as FrameworkElement)?.Tag as string ?? "all";
        _view?.Refresh();
    }

    private void UpdateSummary()
    {
        var sel = _items.Where(i => i.IsChecked).ToList();
        StatSafe.Text = _items.Count(i => i.F.Risk == RiskLevel.Safe).ToString();
        StatSafeHint.Text = _app.IsGhost ? L.T("evidência forte — confira e marque") : L.T("evidência forte — vêm marcados");
        StatCaution.Text = _items.Count(i => i.F.Risk == RiskLevel.Caution).ToString();
        StatDanger.Text = _items.Count(i => i.F.Risk == RiskLevel.Dangerous).ToString();
        StatSelected.Text = $"{sel.Count} de {_items.Count}";
        StatSelectedSize.Text = Format.Bytes(sel.Sum(i => i.Size)) + L.T(" a liberar");
        QuarantineBtn.IsEnabled = sel.Count > 0;
    }

    private void SelectSafe_Click(object sender, RoutedEventArgs e)
    {
        // Clique explícito: marca todos os Seguros liberados (mesmo os que a análise não pré-marcou, como as sobras de programa removido).
        foreach (var i in _items) i.IsChecked = i.CanCheck && i.F.Risk == RiskLevel.Safe;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        // Tudo o que pode ser marcado: Seguros e Atenção; Perigosos só com o desbloqueio ligado; Bloqueados nunca (CanCheck).
        foreach (var i in _items) i.IsChecked = i.CanCheck;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in _items) i.IsChecked = false;
    }

    private void Unlock_Changed(object sender, RoutedEventArgs e)
    {
        if (UnlockBox.IsChecked == true &&
            !Dialog.Confirm(this, L.T("Desbloquear itens perigosos?"),
                L.T("Itens perigosos podem pertencer a outro programa ou ao Windows — removê-los pode quebrar outras coisas.\n\n") +
                L.T("Eles continuarão desmarcados: você terá que marcar um por um, conscientemente. Itens “Bloqueado” (pastas do sistema e do programa principal) nunca podem ser removidos."),
                L.T("Desbloquear"), kind: DialogKind.Danger))
        {
            UnlockBox.IsChecked = false;
            return;
        }
        foreach (var i in _items) i.Unlocked = UnlockBox.IsChecked == true;
    }

    // ---------------- Passo 3 → 4 ----------------

    private async void Quarantine_Click(object sender, RoutedEventArgs e)
    {
        var selected = _items.Where(i => i.IsChecked && i.CanCheck).Select(i => i.F).ToList();
        if (selected.Count == 0) return;

        var danger = selected.Count(f => f.Risk == RiskLevel.Dangerous);
        var caution = selected.Count(f => f.Risk == RiskLevel.Caution);
        var saves = selected.Count(f => f.Category == FindingCategory.Saves);
        var msg = L.F($"{selected.Count} item(ns) — {Format.Bytes(selected.Sum(f => f.SizeBytes ?? 0))}.");
        if (caution > 0) msg += L.F($"\n•  {caution} item(ns) de ATENÇÃO");
        if (saves > 0) msg += L.F($"\n•  {saves} pasta(s) de SAVES") + (BackupSavesBox.IsChecked == true ? L.T(" (com backup .zip antes)") : L.T(" — SEM backup!"));
        if (danger > 0) msg += L.F($"\n•  {danger} item(ns) PERIGOSOS — podem afetar outros programas!");
        msg += _dryRun ? L.T("\n\nModo simulação: nada será alterado.") : L.T("\n\nTudo vai para a quarentena — dá para restaurar depois.");
        if (!Dialog.Confirm(this, _dryRun ? L.T("Simular a remoção?") : L.T("Mover para a quarentena?"), msg, _dryRun ? L.T("Simular") : L.T("Remover"),
                kind: danger > 0 ? DialogKind.Danger : saves > 0 && BackupSavesBox.IsChecked != true ? DialogKind.Warning : DialogKind.Question))
            return;

        _busy = true;
        ShowStep(StepProgress);
        try
        {
            if (BackupSavesBox.IsChecked == true && BackupSavesBox.Visibility == Visibility.Visible && _dryRun)
                Log(L.T("Simulação: o backup dos saves não é criado."));
            else if (BackupSavesBox.IsChecked == true && BackupSavesBox.Visibility == Visibility.Visible)
            {
                var paths = selected.Where(f => f.Category is FindingCategory.Saves or FindingCategory.UserData && f.Kind is FindingKind.Directory or FindingKind.File)
                                    .Select(f => f.Path).ToList();
                if (paths.Count > 0)
                {
                    ProgressTitle.Text = L.T("Fazendo backup dos saves e dados…");
                    var zip = System.IO.Path.Combine(BackupFolderBox.Text.Trim(), $"{SafeName}_{DateTime.Now:yyyyMMdd-HHmm}_saves.zip");
                    var (files, skipped) = await ZipBackup.CreateAsync(zip, paths, Progress, _closeCts.Token);
                    Log(L.F($"Backup dos saves salvo em {zip} ({files} arquivos)."));
                    if (skipped.Count > 0)
                    {
                        foreach (var s in skipped.Take(10)) Log(L.T("  não copiado: ") + s);
                        if (!Dialog.Confirm(this, L.T("Backup incompleto"), L.F($"{skipped.Count} arquivo(s) de saves não entraram no backup (estão em uso?). Continuar mesmo assim?"),
                                L.T("Continuar"), kind: DialogKind.Warning))
                        { ShowStep(StepReview); return; }
                    }
                }
            }

            // Pode ter sido reaberto desde o começo (ou ser um serviço que o desinstalador deixou rodando).
            if (!_dryRun && _preset is null) await OpenPrograms.OfferToCloseAsync(this, _app, Log, _closeCts.Token);

            ProgressTitle.Text = _dryRun ? L.T("Simulando…") : L.T("Movendo para a quarentena…");
            var progress = Progress;
            _session = await Task.Run(() => QuarantineManager.Execute(_app.Name, selected, _dryRun, progress));
            if (!_dryRun) Changed = true;
            ShowResult();
        }
        catch (OperationCanceledException) when (_closeCts.IsCancellationRequested) { }
        catch (Exception ex) { ShowError(ex, StepReview); }
        finally { _busy = false; }
    }

    private void ShowResult()
    {
        var s = _session!;
        ResultList.ItemsSource = s.Items;
        var failed = s.Items.Count(i => i.Status == ItemStatus.Failed);
        if (s.DryRun)
        {
            ResultTitle.Text = L.T("Simulação concluída — nada foi alterado");
            ResultText.Text = L.F($"{s.Items.Count} item(ns) seriam movidos para a quarentena. Desligue o “Modo simulação” no menu lateral para remover de verdade.");
            SetResultIcon("", "#F59E0B");
        }
        else if (failed == 0)
        {
            ResultTitle.Text = _preset != null ? L.T("Pastas removidas") : _app.IsGhost ? L.F($"As sobras de {_app.Name} foram removidas") : L.F($"{_app.Name} foi removido");
            ResultText.Text = L.F($"{s.DoneCount} item(ns) foram para a quarentena ({s.SizeLabel}). O espaço é liberado ao excluir na aba Quarentena") +
                              (App.Settings.AutoPurgeDays > 0 ? L.F($"; após {App.Settings.AutoPurgeDays} dias eu pergunto se pode apagar.") : ".") + L.T(" Para desfazer, use “Restaurar” lá.");
            SetResultIcon("", "#22C55E");
        }
        else
        {
            ResultTitle.Text = L.F($"Removido, com {failed} falha(s)");
            ResultText.Text = L.F($"{s.DoneCount} item(ns) foram para a quarentena. Os que falharam geralmente estão em uso — feche o programa ou agende para a reinicialização.");
            SetResultIcon("", "#F59E0B");
        }
        RebootDeleteBtn.Visibility = !s.DryRun && s.Items.Any(i => i.Status == ItemStatus.Failed && i.Kind is FindingKind.Directory or FindingKind.File)
            ? Visibility.Visible : Visibility.Collapsed;
        ShowStep(StepResult);
    }

    private void SetResultIcon(string glyph, string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        ResultGlyph.Text = glyph;
        ResultGlyph.Foreground = new SolidColorBrush(c);
        ResultCircle.Background = new SolidColorBrush(Color.FromArgb(0x26, c.R, c.G, c.B));
    }

    private void RebootDelete_Click(object sender, RoutedEventArgs e)
    {
        var failed = _session!.Items.Where(i => i.Status == ItemStatus.Failed && i.Kind is FindingKind.Directory or FindingKind.File).ToList();
        if (!Dialog.Confirm(this, L.T("Apagar na reinicialização?"), L.F($"{failed.Count} item(ns) serão apagados DEFINITIVAMENTE (sem quarentena) quando o Windows reiniciar."),
                L.T("Agendar"), kind: DialogKind.Warning)) return;
        int n = failed.Sum(i => Native.ScheduleDeleteOnReboot(i.OriginalPath));
        Dialog.Info(this, L.T("Agendado"), L.F($"{n} arquivo(s)/pasta(s) serão apagados na próxima reinicialização."), DialogKind.Success);
        RebootDeleteBtn.IsEnabled = false;
    }

    // ---------------- Diversos ----------------

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("Pasta para os backups"), InitialDirectory = Directory.Exists(BackupFolderBox.Text) ? BackupFolderBox.Text : "" };
        if (dlg.ShowDialog(this) == true) BackupFolderBox.Text = dlg.FolderName;
    }

    private void Report_Click(object sender, RoutedEventArgs e) { if (_session != null) ReportExport.Save(this, new[] { _session }); }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy && !Dialog.Confirm(this, L.T("Operação em andamento"), L.T("Fechar agora pode deixar a remoção pela metade. Fechar mesmo assim?"), L.T("Fechar"), L.T("Voltar"), DialogKind.Warning))
            { e.Cancel = true; return; }
        try { _closeCts.Cancel(); } catch (Exception swallowed) { DeepUninstaller.Core.Util.Log.Swallowed(swallowed); }
    }
}
