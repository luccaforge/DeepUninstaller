using DeepUninstaller.Core.Util;
using System.Windows;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Processes;

namespace DeepUninstaller.App;

/// <summary>Programa aberto trava arquivos e recria sobras enquanto é removido: avisa e se oferece para fechar.</summary>
static class OpenPrograms
{
    /// <summary>Pergunta (se houver algo aberto) e fecha. Devolve os nomes do que continuou aberto.</summary>
    public static async Task<List<string>> OfferToCloseAsync(Window owner, InstalledApp app, Action<string> log, CancellationToken ct)
    {
        var open = await Task.Run(() => ProgramProcesses.FindOpen(app), ct);
        if (open.Count == 0) return new();
        var lines = open.GroupBy(o => o.Name).Take(8).Select(g => "• " + g.Key + (g.Count() > 1 ? L.F($" ({g.Count()} processos)") : "") + (g.FirstOrDefault(o => o.Title != null)?.Title is { } t ? $" — {t}" : ""));
        var close = Dialog.ConfirmWithOption(owner, L.F($"{app.Name} está aberto"),
            string.Join("\n", lines) + L.T("\n\nAberto, ele trava arquivos e pode recriar o que for removido. Salve o que estiver fazendo nele antes de continuar."),
            L.T("Encerrar à força se ele não fechar sozinho"), out var force, L.T("Fechar o programa"), L.T("Continuar com ele aberto"), DialogKind.Warning);
        if (!close) { log(L.F($"{app.Name} continua aberto: parte dos arquivos pode ficar em uso.")); return open.Select(o => o.Name).Distinct().ToList(); }
        log(L.F($"Fechando {app.Name}…"));
        var still = await ProgramProcesses.CloseAsync(open, force, ct);
        var names = still.Select(o => o.Name).Distinct().ToList();
        log(names.Count == 0 ? L.F($"{app.Name} foi fechado.") : L.F($"Continua aberto: {string.Join(", ", names)}."));
        return names;
    }
}
