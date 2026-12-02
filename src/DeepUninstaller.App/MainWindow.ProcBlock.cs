using System.Windows;
using System.Windows.Controls;
using DeepUninstaller.Core.Processes;

namespace DeepUninstaller.App;

/// <summary>"Encerrar e impedir de reabrir" e a página "Processos bloqueados" (quarentena de processos).</summary>
public partial class MainWindow
{
    private bool _blockBusy;

    // ---------------- Bloquear (página Processos) ----------------

    private async void ProcBlock_Click(object sender, RoutedEventArgs e)
    {
        if (ProcList.SelectedItem is ProcRow row) await BlockGroupsAsync(new List<ProcGroup> { row.G });
    }

    private async void ProcBlockChecked_Click(object sender, RoutedEventArgs e) =>
        await BlockGroupsAsync(_procRows.Where(r => r.IsChecked && r.CanClose).Select(r => r.G).ToList());

    /// <summary>Planeja, confirma uma vez só, aplica e encerra. Serve para um programa ou para todos os marcados.</summary>
    private async Task BlockGroupsAsync(List<ProcGroup> groups)
    {
        groups = groups.Where(g => g.CanClose).SelectMany(g => g.Leaves).Where(g => g.CanClose).Distinct().ToList();
        if (_blockBusy || _procClosing || groups.Count == 0) return;
        _blockBusy = true;
        UpdateProcSelection();
        try
        {
            ProcStatus.Text = groups.Count == 1 ? $"Procurando o que faz {groups[0].Name} reabrir…" : $"Procurando o que faz {groups.Count} programas reabrirem…";
            var plans = await Task.Run(() => groups.Select(ProcessBlocker.Plan).ToList());
            ProcStatus.Text = "";

            // Duas linhas do mesmo programa (ex.: Steam e o navegador da Steam) podem apontar para a mesma mudança: aplica uma vez só.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in plans)
                p.Changes.RemoveAll(c => !seen.Add($"{c.Kind}|{c.Target}|{c.ValueName}"));

            var doable = plans.Where(p => p.Changes.Count > 0).ToList();
            var skipped = plans.Where(p => p.Changes.Count == 0 && !plans.Any(o => o != p && o.Changes.Count > 0 && SharesTarget(o, p))).ToList();
            if (doable.Count == 0)
            {
                Dialog.Info(this, "Nada para desativar",
                    string.Join("\n\n", plans.Select(p => $"{p.Name}: {string.Join(" ", p.Notes)}")), DialogKind.Warning);
                return;
            }

            var sb = new System.Text.StringBuilder("Vou mudar estas configurações do Windows:\n");
            foreach (var p in doable)
            {
                sb.Append($"\n{p.Name}\n");
                foreach (var c in p.Changes) sb.Append($"  • {c.Title}\n");
            }
            var notes = doable.SelectMany(p => p.Notes).Distinct().ToList();
            if (notes.Count > 0) sb.Append("\n" + string.Join("\n", notes) + "\n");
            if (skipped.Count > 0) sb.Append($"\nSem nada para desativar (só serão encerrados): {string.Join(", ", skipped.Select(p => p.Name))}.\n");
            sb.Append("\nAs mudanças continuam valendo mesmo com o DeepUninstaller fechado. Para desfazer, use “Processos bloqueados”.");
            var msg = sb.ToString();

            if (App.Settings.DryRun)
            {
                Dialog.Info(this, "Modo simulação", "Nada foi alterado. Com o modo simulação desligado, isto seria feito:\n\n" + msg, DialogKind.Info);
                return;
            }
            var title = groups.Count == 1 ? $"Impedir {groups[0].Name} de reabrir?" : $"Impedir {groups.Count} programas de reabrir?";
            if (!Dialog.Confirm(this, title, msg, "Bloquear e encerrar",
                    kind: doable.Any(p => p.UsesImageBlock) ? DialogKind.Warning : DialogKind.Question)) return;

            ProcStatus.Text = "Aplicando…";
            var recs = await Task.Run(() => doable.Select(ProcessBlocker.Apply).ToList());
            var ok = recs.Sum(r => r.Changes.Count(c => c.Applied));
            var failed = recs.SelectMany(r => r.Changes).Where(c => c.Error != null).ToList();

            if (ok == 0)
            {
                ProcStatus.Text = "Não consegui aplicar nenhuma mudança: " + (failed.FirstOrDefault()?.Error ?? "erro desconhecido");
                return;
            }

            // Já confirmado acima ("Bloquear e encerrar"): não pergunta de novo.
            var closeStarted = DateTime.UtcNow;
            CloseResult? closed;
            _blockBusy = false;
            try { closed = await CloseProcsAsync(groups, confirm: false); }
            finally { _blockBusy = true; }

            // Confere de verdade: o processo voltou? Só conta processo ABERTO DEPOIS do encerramento — o que ficou
            // aberto esperando "salvar?" não é "reabriu" e não deve levar ao bloqueio forte.
            var applied = recs.Where(r => r.Changes.Any(c => c.Applied)).ToList();
            var reopened = await CheckReopenedAsync(applied, closeStarted, s => ProcStatus.Text = s);
            var held = applied.Count - reopened.Count;
            var text = held > 0 ? $"{held} programa(s) bloqueado(s) e encerrado(s); não reabriram." : "";
            if (closed is { StillOpen.Count: > 0 }) text += $" Ainda aberto(s) esperando você: {string.Join(", ", closed.StillOpen)}.";
            if (failed.Count > 0) text += $" {failed.Count} falha(s) — veja em Processos bloqueados.";

            if (reopened.Count > 0) text += " " + await OfferStrongAsync(reopened);
            await LoadBlockedAsync();
            ProcStatus.Text = text.Trim();
        }
        catch (Exception ex)
        {
            App.LogCrash(ex);
            ProcStatus.Text = "Erro ao bloquear: " + ex.Message;
        }
        finally { _blockBusy = false; UpdateProcSelection(); }
    }

    /// <summary>O plano vazio é de um programa coberto por outro plano (ex.: o navegador da Steam quando a Steam também está marcada)?</summary>
    private static bool SharesTarget(BlockPlan withChanges, BlockPlan empty) =>
        empty.Group != null && empty.Group.WhyHere.Any(w => w.Contains(withChanges.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Espera o Windows ter a chance de reabrir e devolve os que voltaram.</summary>
    private static async Task<List<BlockedProcess>> CheckReopenedAsync(List<BlockedProcess> recs, DateTime sinceUtc, Action<string> status)
    {
        status("Conferindo se o bloqueio segurou…");
        await Task.Delay(TimeSpan.FromSeconds(8));
        return await Task.Run(() => recs.Where(r => ProcessBlocker.ReopenedSince(r, sinceUtc)).ToList());
    }

    /// <summary>Oferece o bloqueio forte para quem reabriu; aplica, confere de novo e devolve o resumo.</summary>
    private async Task<string> OfferStrongAsync(List<BlockedProcess> reopened, bool afterReopen = true)
    {
        var names = string.Join(", ", reopened.Select(r => r.Name));
        var plans = await Task.Run(() => reopened.Select(ProcessBlocker.StrongPlan).ToList());
        var doable = plans.Where(p => p.Changes.Count > 0).ToList();
        if (doable.Count == 0)
        {
            Dialog.Info(this, "Ainda reabre", $"{names} reabriu mesmo com o bloqueio.\n\n" + string.Join("\n\n", plans.SelectMany(p => p.Notes).Distinct()), DialogKind.Warning);
            return $"{names} reabriu e não há bloqueio mais forte seguro.";
        }

        var sb = new System.Text.StringBuilder(afterReopen
            ? $"{names} reabriu: o Windows (ou outro programa) abre de novo mesmo com o bloqueio comum.\n\nBloqueio forte:\n"
            : "Bloqueio forte — além do bloqueio comum, isto será feito:\n");
        foreach (var p in doable)
        {
            sb.Append($"\n{p.Name}\n");
            foreach (var c in p.Changes) sb.Append($"  • {c.Title}\n");
        }
        sb.Append("\n" + string.Join("\n", doable.SelectMany(p => p.Notes).Distinct()));
        sb.Append("\n\nTudo pode ser desfeito em “Processos bloqueados” → Restaurar.");
        if (!Dialog.Confirm(this, "Aplicar bloqueio forte?", sb.ToString(), "Aplicar bloqueio forte", kind: DialogKind.Warning))
            return $"{names} reabriu (bloqueio forte não aplicado).";

        var since = DateTime.UtcNow;
        var recs = await Task.Run(() => doable.Select(ProcessBlocker.Apply).ToList());
        var still = await CheckReopenedAsync(recs, since, s => ProcStatus.Text = s);
        var errors = doable.SelectMany(p => p.Changes).Where(c => c.Error != null).Select(c => c.Error).ToList();
        if (still.Count == 0) return $"Bloqueio forte aplicado: {names} não reabriu.";
        return $"Mesmo com o bloqueio forte, {string.Join(", ", still.Select(r => r.Name))} ainda reabriu" +
               (errors.Count > 0 ? $" ({errors.Count} mudança(s) falharam: {errors[0]})." : ". Reinicie o PC para o Windows aplicar a política e confira de novo em Processos bloqueados.");
    }

    // ---------------- Página "Processos bloqueados" ----------------

    private async Task LoadBlockedAsync()
    {
        var selectedId = (BlockedList.SelectedItem as BlockedProcess)?.Id;
        var list = await Task.Run(ProcessBlocker.LoadWithStatus);
        BlockedList.ItemsSource = list;
        BlockedList.SelectedItem = list.FirstOrDefault(r => r.Id == selectedId) ?? list.FirstOrDefault();
        BlockedEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BlockedDetail.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BlockedList.Visibility = BlockedDetail.Visibility;
        NavProcBlockCount.Text = list.Count > 0 ? list.Count.ToString() : "";
        var undone = list.Count(r => r.Undone);
        BlockedStatus.Text = undone > 0 ? $"{undone} programa(s) desfizeram parte do bloqueio (provavelmente ao atualizar). Use “Bloquear de novo”." : "";
        UpdateBlockedSelection();
    }

    private void BlockedList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateBlockedSelection();

    private void UpdateBlockedSelection()
    {
        var r = BlockedList.SelectedItem as BlockedProcess;
        BlockedChangesList.ItemsSource = r?.Changes;
        BlockedPath.Text = r?.ExePath ?? "";
        BlockedRestoreBtn.IsEnabled = r != null && !_blockBusy;
        BlockedReapplyBtn.IsEnabled = r is { Undone: true } && !_blockBusy;
        BlockedStrongBtn.IsEnabled = r is { Strong: false } && !_blockBusy;
    }

    private async void BlockedRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_blockBusy || BlockedList.SelectedItem is not BlockedProcess r) return;
        if (!Dialog.Confirm(this, $"Restaurar {r.Name}?",
                "Todas as configurações mudadas voltam a ser como eram. O programa volta a poder iniciar sozinho (ele não é aberto agora; abre na próxima vez que o Windows ou o programa quiser).",
                "Restaurar")) return;
        _blockBusy = true;
        UpdateBlockedSelection();
        try
        {
            var errors = await Task.Run(() => ProcessBlocker.Restore(r));
            await LoadBlockedAsync();
            BlockedStatus.Text = errors.Count == 0 ? $"{r.Name} restaurado." : $"{r.Name}: {errors.Count} item(ns) não puderam ser restaurados. {errors[0]}";
        }
        catch (Exception ex) { App.LogCrash(ex); BlockedStatus.Text = "Erro ao restaurar: " + ex.Message; }
        finally { _blockBusy = false; UpdateBlockedSelection(); }
    }

    private async void BlockedStrong_Click(object sender, RoutedEventArgs e)
    {
        if (_blockBusy || BlockedList.SelectedItem is not BlockedProcess r) return;
        _blockBusy = true;
        UpdateBlockedSelection();
        try
        {
            if (App.Settings.DryRun)
            {
                var plan = await Task.Run(() => ProcessBlocker.StrongPlan(r));
                var what = plan.Changes.Count == 0 ? "Nada: não há bloqueio forte seguro para este programa."
                    : "• " + string.Join("\n• ", plan.Changes.Select(c => c.Title));
                Dialog.Info(this, "Modo simulação", "Nada foi alterado. Com o modo simulação desligado, isto seria feito:\n\n" +
                    what + "\n\n" + string.Join("\n", plan.Notes), DialogKind.Info);
                return;
            }
            BlockedStatus.Text = await OfferStrongAsync(new List<BlockedProcess> { r }, afterReopen: r.Running);
            var keep = BlockedStatus.Text;
            await LoadBlockedAsync();
            BlockedStatus.Text = keep;
        }
        catch (Exception ex) { App.LogCrash(ex); BlockedStatus.Text = "Erro: " + ex.Message; }
        finally { _blockBusy = false; UpdateBlockedSelection(); }
    }

    private async void BlockedReapply_Click(object sender, RoutedEventArgs e)
    {
        if (_blockBusy || BlockedList.SelectedItem is not BlockedProcess r) return;
        _blockBusy = true;
        UpdateBlockedSelection();
        try
        {
            await Task.Run(() => ProcessBlocker.Reapply(r));
            await LoadBlockedAsync();
            BlockedStatus.Text = $"{r.Name} bloqueado de novo.";
        }
        catch (Exception ex) { App.LogCrash(ex); BlockedStatus.Text = "Erro: " + ex.Message; }
        finally { _blockBusy = false; UpdateBlockedSelection(); }
    }
}
