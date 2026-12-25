using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using DeepUninstaller.Core.Processes;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>Página "Processos": gerenciador de tarefas que explica o porquê de cada programa estar rodando.</summary>
public partial class MainWindow
{
    private readonly ProcessCollector _procCollector = new();
    private readonly ObservableCollection<ProcRow> _procRows = new();
    private readonly Dictionary<string, ProcRow> _procByKey = new();
    private ListCollectionView? _procView;
    private DispatcherTimer? _procTimer;
    private bool _procBusy, _procLoadedOnce, _procClosing;
    private string _procFilterTag = "all", _procSortTag = "mem";

    // ---------------- Ciclo de vida da página ----------------

    private void ProcsPageChanged()
    {
        if (PageProcs is null) return;
        if (NavProcs.IsChecked == true)
        {
            EnsureProcView();
            _ = RefreshProcsAsync();
        }
        UpdateProcTimer();
    }

    private void UpdateProcTimer()
    {
        if (ProcAutoBox is null) return;
        bool run = NavProcs.IsChecked == true && ProcAutoBox.IsChecked == true;
        if (run)
        {
            if (_procTimer == null)
            {
                _procTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                _procTimer.Tick += async (_, _) =>
                {
                    if (WindowState == WindowState.Minimized || !IsVisible || _procClosing) return;
                    await RefreshProcsAsync();
                };
            }
            _procTimer.Start();
        }
        else _procTimer?.Stop();
    }

    private void EnsureProcView()
    {
        if (_procView != null) return;
        _procView = new ListCollectionView(_procRows) { Filter = o => ProcMatches((ProcRow)o) };
        ApplyProcSort();
        ProcList.ItemsSource = _procView;
    }

    // ---------------- Leitura e atualização ----------------

    private async Task RefreshProcsAsync()
    {
        if (_procBusy) return;
        _procBusy = true;
        bool summary = App.Settings.ProcSummaryMode;
        if (!_procLoadedOnce) ProcBusy.Visibility = Visibility.Visible;
        try
        {
            var (snap, groups) = await Task.Run(() =>
            {
                var s = _procCollector.Collect();
                var all = ProcessAdvisor.Analyze(s, Environment.ProcessId);
                return (s, summary ? ProcessSummarizer.Summarize(all) : all);
            });
            ApplyProcs(snap, groups);
            _procLoadedOnce = true;
        }
        catch (Exception ex)
        {
            App.LogCrash(ex);
            ProcStatus.Text = L.T("Não consegui ler os processos: ") + ex.Message;
        }
        finally
        {
            ProcBusy.Visibility = Visibility.Collapsed;
            _procBusy = false;
        }
    }

    private void ApplyProcs(ProcessSnapshot snap, List<ProcGroup> groups)
    {
        var seen = new HashSet<string>();
        foreach (var g in groups)
        {
            seen.Add(g.Key);
            if (_procByKey.TryGetValue(g.Key, out var row)) row.Update(g);
            else
            {
                row = new ProcRow(g) { Changed = UpdateProcSelection };
                _procByKey[g.Key] = row;
                _procRows.Add(row);
            }
        }
        foreach (var gone in _procByKey.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _procRows.Remove(_procByKey[gone]);
            _procByKey.Remove(gone);
        }

        // Não reordena enquanto o mouse está na lista: as linhas pulariam debaixo do clique.
        if (ProcList is { IsMouseOver: false }) _procView?.Refresh();

        // Cartão de memória
        var m = snap.Memory;
        RamText.Text = L.F($"{Format.Bytes(m.Used)} de {Format.Bytes(m.Total)} em uso");
        RamPercent.Text = $"{m.Percent}%";
        RamUsedCol.Width = new GridLength(Math.Max(m.Percent, 0.001), GridUnitType.Star);
        RamFreeCol.Width = new GridLength(Math.Max(100 - m.Percent, 0.001), GridUnitType.Star);

        var suggested = groups.Where(g => g.IsSuggested).ToList();
        long reclaimable = suggested.Sum(g => g.Memory);
        ProcSuggestText.Text = suggested.Count == 0
            ? L.T("Nada a sugerir agora: nenhum processo parece desperdício de RAM.")
            : L.F($"{suggested.Count} programa(s) dispensáveis ocupam {Format.Bytes(reclaimable)}. Marque e encerre para devolver essa RAM.");
        ProcSuggestBtn.IsEnabled = suggested.Count > 0;
        NavProcsCount.Text = suggested.Count > 0 ? suggested.Count.ToString() : "";

        // Contadores dos filtros
        ProcChipAll.Content = L.F($"Todos  {groups.Count}");
        ProcChipSug.Content = L.F($"Sugeridos  {suggested.Count}");
        ProcChipOpt.Content = L.F($"Dispensáveis  {groups.Count(g => g.Verdict is ProcVerdict.Optional or ProcVerdict.Reclaim)}");
        ProcChipKeep.Content = L.F($"Em uso  {groups.Count(g => g.Verdict == ProcVerdict.Keep)}");
        ProcChipCrit.Content = L.F($"Essenciais  {groups.Count(g => g.Verdict is ProcVerdict.Critical or ProcVerdict.Suspicious)}");

        UpdateProcEmpty();
        UpdateProcSelection();
    }

    // ---------------- Filtro, busca e ordem ----------------

    private bool ProcMatches(ProcRow r)
    {
        var g = r.G;
        bool pass = _procFilterTag switch
        {
            "suggested" => g.IsSuggested,
            "optional" => g.Verdict is ProcVerdict.Optional or ProcVerdict.Reclaim,
            "keep" => g.Verdict == ProcVerdict.Keep,
            "critical" => g.Verdict is ProcVerdict.Critical or ProcVerdict.Suspicious,
            _ => true,
        };
        if (!pass) return false;
        var q = ProcSearch?.Text.Trim() ?? "";
        if (q.Length == 0) return true;
        return g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || g.ExeName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || (g.Company?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (g.ExePath?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void ProcFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (ProcList is null || sender is not RadioButton { Tag: string tag }) return;
        _procFilterTag = tag;
        _procView?.Refresh();
        UpdateProcEmpty();
    }

    private void ProcFilter_Changed(object sender, TextChangedEventArgs e)
    {
        if (ProcList is null) return;
        _procView?.Refresh();
        UpdateProcEmpty();
    }

    private void ProcSort_Checked(object sender, RoutedEventArgs e)
    {
        if (ProcList is null || sender is not RadioButton { Tag: string tag }) return;
        _procSortTag = tag;
        ApplyProcSort();
    }

    private void ApplyProcSort()
    {
        if (_procView == null) return;
        using (_procView.DeferRefresh())
        {
            _procView.SortDescriptions.Clear();
            switch (_procSortTag)
            {
                case "cpu":
                    _procView.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(ProcRow.Cpu), System.ComponentModel.ListSortDirection.Descending));
                    _procView.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(ProcRow.Memory), System.ComponentModel.ListSortDirection.Descending));
                    break;
                case "name":
                    _procView.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(ProcRow.Name), System.ComponentModel.ListSortDirection.Ascending));
                    break;
                default:
                    _procView.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(ProcRow.Memory), System.ComponentModel.ListSortDirection.Descending));
                    break;
            }
        }
    }

    private void UpdateProcEmpty() => ProcEmpty.Visibility = _procLoadedOnce && _procView != null && _procView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;

    // ---------------- Seleção ----------------

    private void ProcList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = ProcList.SelectedItem as ProcRow;
        ProcDetail.DataContext = row;
        ProcDetail.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        ProcDetailEmpty.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        if (row != null) ProcDetail.ScrollToTop();
    }

    private void UpdateProcSelection()
    {
        if (ProcCloseBtn is null) return;
        var sel = _procRows.Where(r => r.IsChecked).ToList();
        ProcCloseBtn.IsEnabled = sel.Count > 0 && !_procClosing;
        ProcBlockBtn.IsEnabled = sel.Count > 0 && !_procClosing && !_blockBusy;
        if (sel.Count > 0 && !_procClosing && !_blockBusy) ProcStatus.Text = L.F($"{sel.Count} marcado(s) — devolve cerca de {Format.Bytes(sel.Sum(r => r.Memory))} de RAM.");
    }

    private void ProcSuggest_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _procRows) r.IsChecked = r.IsSuggested && r.CanClose;
        if (!_procRows.Any(r => r.IsChecked)) ProcStatus.Text = L.T("Nada a sugerir agora.");
        ProcChipSug.IsChecked = true;   // mostra só as sugeridas para você revisar antes de encerrar
    }

    private void ProcClearChecks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _procRows) r.IsChecked = false;
        ProcStatus.Text = "";
    }

    private void ProcRefresh_Click(object sender, RoutedEventArgs e)
    {
        _procView?.Refresh();
        _ = RefreshProcsAsync();
    }

    private void ProcAuto_Click(object sender, RoutedEventArgs e) => UpdateProcTimer();

    private void ProcSummary_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.ProcSummaryMode = ProcSummaryBox.IsChecked == true;
        App.Settings.Save();
        foreach (var r in _procRows) r.IsChecked = false;   // as linhas mudam de forma: as marcações antigas não valem mais
        _ = RefreshProcsAsync();
    }

    private void ProcOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ProcList.SelectedItem is ProcRow { HasPath: true } r)
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{r.G.ExePath}\"") { UseShellExecute = true }); }
            catch (Exception ex) { App.LogCrash(ex); }
        }
    }

    // ---------------- Encerrar ----------------

    private async void ProcCloseChecked_Click(object sender, RoutedEventArgs e) =>
        await CloseProcsAsync(_procRows.Where(r => r.IsChecked).Select(r => r.G).ToList());

    private async void ProcCloseOne_Click(object sender, RoutedEventArgs e)
    {
        if (ProcList.SelectedItem is ProcRow r) await CloseProcsAsync(new List<ProcGroup> { r.G });
    }

    /// <param name="confirm">false quando quem chamou já pediu confirmação (ex.: "Bloquear e encerrar").</param>
    private async Task<CloseResult?> CloseProcsAsync(List<ProcGroup> targets, bool confirm = true)
    {
        targets = targets.Where(g => g.CanClose).SelectMany(g => g.Leaves).Where(g => g.CanClose).Distinct().ToList();   // linha resumida = cada programa dela
        if (_procClosing || targets.Count == 0) return null;

        // Uma única confirmação, e só quando existe risco real de perder trabalho.
        var risky = targets.Where(g => g.HasWindow || g.Verdict == ProcVerdict.Keep).ToList();
        if (confirm && risky.Count > 0)
        {
            var names = string.Join(", ", risky.Take(4).Select(g => g.Name)) + (risky.Count > 4 ? L.F($" e mais {risky.Count - 4}") : "");
            var msg = $"{names}: {(risky.Count == 1 ? L.T("tem janela aberta ou está em uso") : L.T("têm janela aberta ou estão em uso"))}. " +
                      L.T("Vou pedir para fechar, e o que não foi salvo pode ser perdido.");
            if (!Dialog.Confirm(this, L.T("Fechar programas em uso?"), msg, L.T("Fechar"), kind: DialogKind.Warning)) return null;
        }

        _procClosing = true;
        UpdateProcSelection();
        ProcStatus.Text = L.T("Encerrando…");
        bool children = ProcChildrenBox.IsChecked == true;
        CloseResult result;
        try { result = await Task.Run(() => ProcessCloser.Close(targets, children)); }
        catch (Exception ex)
        {
            App.LogCrash(ex);
            ProcStatus.Text = L.T("Erro ao encerrar: ") + ex.Message;
            _procClosing = false;
            UpdateProcSelection();
            return null;
        }

        foreach (var r in _procRows) r.IsChecked = false;
        var parts = new List<string>();
        parts.Add(result.ClosedProcesses > 0
            ? L.F($"Encerrado(s) {result.ClosedNames.Count} programa(s), {result.ClosedProcesses} processo(s): cerca de {Format.Bytes(result.FreedBytes)} liberados.")
            : L.T("Nada foi encerrado."));
        if (result.Failed.Count > 0) parts.Add($"{result.Failed.Count} falha(s): {result.Failed[0]}");
        if (result.Blocked.Count > 0) parts.Add(L.F($"{result.Blocked.Count} bloqueado(s) por segurança."));
        ProcStatus.Text = string.Join(" ", parts);

        if (result.StillOpen.Count > 0)
            Dialog.Info(this, L.T("Ainda aberto"),
                L.F($"{string.Join(", ", result.StillOpen)} recebeu o pedido para fechar, mas continua aberto. Provavelmente está perguntando se você quer salvar. ") +
                L.T("Resolva na janela dele; não derrubei o programa à força para não perder o seu trabalho."), DialogKind.Info);

        _procClosing = false;
        UpdateProcSelection();
        await Task.Delay(500);   // dá tempo do Windows devolver a memória antes de ler de novo
        await RefreshProcsAsync();
        return result;
    }
}
