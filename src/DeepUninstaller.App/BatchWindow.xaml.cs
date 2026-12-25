using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Monitor;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>Um programa da remoção em lote e em que pé ele está.</summary>
public partial class BatchRow : ObservableObject
{
    public AppItem Item { get; }
    public InstalledApp App => Item.App;
    public BatchRow(AppItem item) { Item = item; status = Plan(item.App); }

    [ObservableProperty] private string status;
    [ObservableProperty] private Brush statusBrush = Neutral;
    public Evidence? Evidence { get; set; }
    /// <summary>Continua instalado: as sobras dele não são procuradas (seriam arquivos em uso).</summary>
    public bool Failed { get; private set; }

    private static readonly Brush Neutral = Brushes_.Muted;
    public void Set(string text) { Status = text; StatusBrush = Neutral; }
    public void Done(string text) { Status = text; StatusBrush = Brushes_.Safe; }
    public void Fail(string text) { Status = text; StatusBrush = Brushes_.Caution; Failed = true; }

    private static string Plan(InstalledApp a) =>
        !NativeUninstaller.HasNativeUninstaller(a) ? L.T("Sem desinstalador: só a limpeza do DeepUninstaller")
        : NativeUninstaller.SupportsSilent(a) ? L.T("Desinstala sem perguntas")
        : a.Source == AppSource.Steam ? L.T("Vai pedir confirmação na janela da Steam")
        : L.T("Vai abrir a janela do desinstalador dele");

    public override string ToString() => $"{Item.Name}, {Status}";
}

/// <summary>Desinstala vários programas em sequência e junta a revisão das sobras no final.</summary>
public partial class BatchWindow : Window
{
    private enum Step { Options, Working, Review, Done }

    private readonly List<BatchRow> _rows;
    private readonly IReadOnlyList<InstalledApp> _others;
    private readonly bool _dryRun = App.Settings.DryRun;
    private readonly CancellationTokenSource _closeCts = new();
    private CancellationTokenSource? _skipCts;
    private readonly List<FindingItem> _items = new();
    private readonly List<QuarantineSession> _sessions = new();
    private Step _step = Step.Options;

    /// <summary>True se algo foi realmente alterado (para recarregar a lista).</summary>
    public bool Changed { get; private set; }

    public BatchWindow(IReadOnlyList<AppItem> items, IReadOnlyList<InstalledApp> all)
    {
        InitializeComponent();
        _rows = items.Select(i => new BatchRow(i)).ToList();
        var batch = items.Select(i => i.App).ToHashSet();
        _others = all.Where(a => !batch.Contains(a)).ToList();   // uns dos outros eles não precisam ser protegidos: todos vão sair
        AppsList.ItemsSource = _rows;
        DryRunBadge.Visibility = _dryRun ? Visibility.Visible : Visibility.Collapsed;
        RestorePointBox.IsChecked = App.Settings.RestorePoint;
        HeadTitle.Text = L.F($"Desinstalar {_rows.Count} programas");
        HeadText.Text = L.F($"{Format.Bytes(items.Sum(i => i.Size))} no total. Confira a lista antes de começar.");
        var warn = App.IsAdmin ? "" : L.T("Sem permissão de administrador: parte não poderá ser removida.");
        FootText.Text = warn;
        Closing += OnClosing;
    }

    private async void Main_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            switch (_step)
            {
                case Step.Options: await RunAsync(); break;
                case Step.Review: await QuarantineAsync(); break;
                case Step.Done: Close(); break;
            }
        }
        catch (OperationCanceledException) { /* a janela foi fechada */ }
        catch (Exception ex)
        {
            App.LogCrash(ex);
            SetStep(Step.Done);
            HeadTitle.Text = L.T("Ocorreu um erro");
            HeadText.Text = ex.Message;
        }
    }

    private void SetStep(Step s)
    {
        _step = s;
        static Visibility V(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        OptionsPanel.Visibility = V(s == Step.Options);
        Busy.Visibility = V(s == Step.Working);
        AppsPanel.Visibility = V(s != Step.Review);
        FindingsList.Visibility = SelectSafeBtn.Visibility = SelectNoneBtn.Visibility = V(s == Step.Review);
        MainBtn.Visibility = V(s != Step.Working);
        CancelBtn.Visibility = V(s != Step.Done);
        ReportBtn.Visibility = V(s == Step.Done && _sessions.Count > 0);
        if (s == Step.Review) MainBtn.Content = _dryRun ? L.T("Simular remoção") : L.T("Mover para a quarentena");
        if (s == Step.Done) { MainBtn.Content = L.T("Concluir"); MainBtn.IsEnabled = true; }
    }

    // ---------------- Desinstalar e procurar ----------------

    private async Task RunAsync()
    {
        var ct = _closeCts.Token;
        bool native = NativeBox.IsChecked == true, silent = SilentBox.IsChecked == true, point = RestorePointBox.IsChecked == true;
        SetStep(Step.Working);
        FootText.Text = "";

        if (point && !_dryRun)
        {
            HeadTitle.Text = L.T("Criando o ponto de restauração…");
            var why = await RestorePoint.CreateAsync(L.F($"DeepUninstaller: {_rows.Count} programas"), ct);
            if (why != null && !Dialog.Confirm(this, L.T("Ponto de restauração não criado"), why + L.T(".\n\nContinuar sem ele? A quarentena continua funcionando."), L.T("Continuar"), kind: DialogKind.Warning)) { Close(); return; }
        }

        // As pistas (pastas, nomes, executáveis) têm que ser lidas ANTES: o desinstalador apaga o registro de onde elas saem.
        HeadTitle.Text = L.T("Analisando os programas…");
        var traces = await Task.Run(InstallMonitor.ListTraces, ct);
        foreach (var r in _rows)
        {
            r.Set(L.T("Analisando…"));
            r.Evidence = await Task.Run(() => EvidenceBuilder.Build(r.App, _others, InstallMonitor.FindFor(r.App, traces)), ct);
            r.Set(L.T("Na fila"));
        }

        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            ct.ThrowIfCancellationRequested();
            HeadTitle.Text = L.F($"Removendo {r.Item.Name}");
            HeadText.Text = L.F($"Programa {i + 1} de {_rows.Count}");
            AppsList.ScrollIntoView(r);
            if (_dryRun) { r.Set(L.T("Simulação: o desinstalador não é executado")); continue; }
            await OpenPrograms.OfferToCloseAsync(this, r.App, r.Set, ct);
            if (!native || !NativeUninstaller.HasNativeUninstaller(r.App)) { r.Set(L.T("Sem desinstalador: seguindo para a limpeza")); continue; }
            await UninstallOneAsync(r, silent, ct);
        }

        HeadTitle.Text = L.T("Procurando o que sobrou…");
        var failedDirs = _rows.Where(r => r.Failed).SelectMany(r => r.Evidence!.InstallDirs).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            HeadText.Text = L.F($"Programa {i + 1} de {_rows.Count}: {r.Item.Name}");
            if (r.Failed) continue;
            var progress = new Progress<string>(s => { if (_step == Step.Working && !r.Failed) r.Set(s); });
            List<Finding> found;
            try { found = await ScanEngine.RunAsync(r.Evidence!, progress, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { App.LogCrash(ex); r.Fail(L.T("Erro na busca: ") + ex.Message); continue; }
            int n = 0;
            foreach (var f in found)
            {
                // Programa que não saiu: nada que encoste nele pode ir junto com os outros.
                if (f.Kind is FindingKind.Directory or FindingKind.File && failedDirs.Any(d => PathUtil.IsUnderOrEqual(f.Path, d) || PathUtil.IsUnderOrEqual(d, f.Path))) continue;
                if (!seen.Add($"{f.Kind}|{f.DisplayPath}")) continue;   // sobra em comum: aparece uma vez só
                var item = new FindingItem(f) { Owner = r };
                item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FindingItem.IsChecked)) UpdateSummary(); };
                _items.Add(item);
                n++;
            }
            await Task.Yield();
            r.Set(n == 0 ? L.T("Nenhuma sobra encontrada") : L.F($"{n} sobra(s) encontradas"));
        }

        if (_items.Count == 0) { Finish(); return; }
        var view = new ListCollectionView(_items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FindingItem.OwnerName)));
        FindingsList.ItemsSource = view;
        SetStep(Step.Review);
        HeadTitle.Text = L.T("Revise as sobras");
        var failed = _rows.Where(r => r.Failed).ToList();
        HeadText.Text = L.T("Os itens com evidência forte já vêm marcados. Itens perigosos só podem ser removidos pela tela individual do programa.") +
                        (failed.Count > 0 ? L.F($"\nNão saíram e ficaram de fora: {string.Join(", ", failed.Select(r => $"{r.Item.Name} ({r.Status})"))}.") : "");
        UpdateSummary();
    }

    private async Task UninstallOneAsync(BatchRow r, bool silent, CancellationToken ct)
    {
        Changed = true;
        var quiet = silent && NativeUninstaller.SupportsSilent(r.App);
        r.Set(quiet ? L.T("Desinstalando…") : L.T("Aguardando você concluir na janela do desinstalador…"));
        using var skip = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _skipCts = skip;
        SkipBtn.Visibility = Visibility.Visible;
        try
        {
            // Depois que o desinstalador fecha, 3 minutos bastam para o registro sumir; a Steam só começa quando você confirma lá.
            var limit = TimeSpan.FromMinutes(r.App.Source == AppSource.Steam ? 30 : 3);
            var why = await NativeUninstaller.UninstallAndWaitAsync(r.App, quiet, limit, skip.Token);
            if (why != null) r.Fail(why); else r.Done(L.T("Desinstalado"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (NativeUninstaller.StillInstalled(r.App)) r.Fail(L.T("Pulado: continua instalado")); else r.Done(L.T("Desinstalado"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Warn("Desinstalador falhou no lote", ex); r.Fail(L.T("Não foi possível executar o desinstalador: ") + ex.Message); }
        finally { SkipBtn.Visibility = Visibility.Collapsed; _skipCts = null; }
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => _skipCts?.Cancel();

    // ---------------- Revisão ----------------

    private void UpdateSummary()
    {
        var sel = _items.Where(i => i.IsChecked).ToList();
        FootText.Text = L.F($"{sel.Count} de {_items.Count} marcados • {Format.Bytes(sel.Sum(i => i.Size))} a liberar");
        MainBtn.IsEnabled = _step != Step.Review || sel.Count > 0;
    }

    private void SelectSafe_Click(object sender, RoutedEventArgs e) { foreach (var i in _items) i.IsChecked = i.CanCheck && i.F.Risk == RiskLevel.Safe; }
    private void SelectNone_Click(object sender, RoutedEventArgs e) { foreach (var i in _items) i.IsChecked = false; }

    private async Task QuarantineAsync()
    {
        var selected = _items.Where(i => i.IsChecked && i.CanCheck).ToList();
        if (selected.Count == 0) return;
        var caution = selected.Count(i => i.F.Risk == RiskLevel.Caution);
        var saves = selected.Count(i => i.F.Category == FindingCategory.Saves);
        var msg = L.F($"{selected.Count} item(ns) de {selected.Select(i => i.Owner).Distinct().Count()} programa(s) — {Format.Bytes(selected.Sum(i => i.Size))}.");
        if (caution > 0) msg += L.F($"\n•  {caution} item(ns) de ATENÇÃO");
        if (saves > 0) msg += L.F($"\n•  {saves} pasta(s) de SAVES de jogo");
        msg += _dryRun ? L.T("\n\nModo simulação: nada será alterado.") : L.T("\n\nTudo vai para a quarentena — dá para restaurar depois.");
        if (!Dialog.Confirm(this, _dryRun ? L.T("Simular a remoção?") : L.T("Mover para a quarentena?"), msg, _dryRun ? L.T("Simular") : L.T("Remover"), kind: saves > 0 ? DialogKind.Warning : DialogKind.Question)) return;

        SetStep(Step.Working);
        HeadTitle.Text = _dryRun ? L.T("Simulando…") : L.T("Movendo para a quarentena…");
        foreach (var g in selected.GroupBy(i => i.Owner!).ToList())
        {
            _closeCts.Token.ThrowIfCancellationRequested();
            var r = g.Key;
            HeadText.Text = r.Item.Name;
            var findings = g.Select(i => i.F).ToList();
            var progress = new Progress<string>(s => { if (_step == Step.Working) FootText.Text = s; });
            try
            {
                var s = await Task.Run(() => QuarantineManager.Execute(r.App.Name, findings, _dryRun, progress));
                _sessions.Add(s);
                if (!_dryRun) Changed = true;
                if (s.DryRun) r.Set(L.F($"{s.Items.Count} item(ns) seriam movidos"));
                else if (s.FailedCount > 0) r.Fail(L.F($"{s.DoneCount} item(ns) na quarentena, {s.FailedCount} falha(s) (em uso?)"));
                else r.Done(L.F($"{s.DoneCount} item(ns) na quarentena ({s.SizeLabel})"));
            }
            catch (Exception ex) { App.LogCrash(ex); r.Fail(L.T("Erro ao remover: ") + ex.Message); }
        }
        Finish();
    }

    private void Finish()
    {
        SetStep(Step.Done);
        var bad = _rows.Count(r => r.Failed);
        HeadTitle.Text = _dryRun ? L.T("Simulação concluída — nada foi alterado") : bad == 0 ? L.T("Pronto") : L.F($"Concluído, com {bad} pendência(s)");
        HeadText.Text = _dryRun ? L.T("Desligue o “Modo simulação” no menu lateral para remover de verdade.")
            : _sessions.Count > 0 ? L.T("O que foi removido está na Quarentena, uma remoção por programa. Dá para restaurar qualquer uma.") : L.T("Nenhuma sobra foi removida.");
        FootText.Text = "";
    }

    private void Report_Click(object sender, RoutedEventArgs e) => ReportExport.Save(this, _sessions);
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_step == Step.Working && !Dialog.Confirm(this, L.T("Operação em andamento"), L.T("Fechar agora interrompe a fila: os programas que faltam não são removidos. Fechar mesmo assim?"), L.T("Fechar"), L.T("Voltar"), DialogKind.Warning))
        { e.Cancel = true; return; }
        _closeCts.Cancel();
    }
}
